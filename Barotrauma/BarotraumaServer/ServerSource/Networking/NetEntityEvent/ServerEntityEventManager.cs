using Barotrauma.Extensions;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Barotrauma.Networking
{
    public class ServerEntityEvent : NetEntityEvent
    {
        public readonly IServerSerializable Serializable;

#if DEBUG
        public string StackTrace;
#endif

        private double createTime;
        public double CreateTime
        {
            get { return createTime; }
        }

        public void ResetCreateTime()
        {
            createTime = Timing.TotalTime;
        }

        /// <inheritdoc cref="NetworkMember.CreateEntityEvent"/>
        public ServerEntityEvent(IServerSerializable serializableEntity, UInt16 id, Option<uint> pluginContentPackageHash)
            : base(serializableEntity, id, pluginContentPackageHash)
        {
            Serializable = serializableEntity;
            createTime = Timing.TotalTime;

#if DEBUG
            StackTrace = Environment.StackTrace.CleanupStackTrace();
#endif
        }

        internal sealed record ReplayData(byte[] Bytes, string Description) : IData;

        internal ServerEntityEvent(ServerEntityEvent source, ReplayData replay)
            : base(source.EntityID, source.ID)
        {
            createTime = source.CreateTime;
            Sent = source.Sent;
            SetData(replay);
        }

        public void Write(IWriteMessage msg, Client recipient)
        {
            if (Data is ReplayData replay)
            {
                msg.WriteBytes(replay.Bytes, 0, replay.Bytes.Length);
                return;
            }
            Serializable.ServerEventWrite(msg, recipient, Data);
        }
    }

    public class ServerEntityEventManager : NetEntityEventManager
    {
        private readonly List<ServerEntityEvent> events;

        //list of unique events (i.e. !IsDuplicate) created during the round
        //used for syncing clients who join mid-round
        private readonly List<ServerEntityEvent> uniqueEvents;
        private Dictionary<Entity, List<ServerEntityEvent>> uniqueEventsByEntity = new(ReferenceEqualityComparer.Instance);
        private int replayCleanupIndex;
        private double nextReplayCleanup;
        private static readonly ParallelPatchContract statusWriter = new(
            [typeof(ServerEntityEvent).GetMethod(nameof(ServerEntityEvent.Write)),
             typeof(Item).GetMethod(nameof(Item.ServerEventWrite))],
            [typeof(Item).GetMethod(nameof(Item.ServerEventWrite))], []);
        private static readonly ParallelPatchContract spawnerWriters = new(
            originalEntries:
            [
                typeof(ServerEntityEvent).GetMethod(nameof(ServerEntityEvent.Write)),
                typeof(EntitySpawner).GetMethod(nameof(EntitySpawner.ServerEventWrite)),
                typeof(Item).GetMethod(nameof(Item.WriteSpawnData)),
                typeof(Character).GetMethod(nameof(Character.WriteSpawnData))
            ],
            reordered:
            [
                typeof(Item).GetMethod(nameof(Item.WriteSpawnData)),
                typeof(Character).GetMethod(nameof(Character.WriteSpawnData)),
                typeof(EntitySpawner).GetMethod(nameof(EntitySpawner.ServerEventWrite))
            ],
            workers: []);

        private UInt16 lastSentToAll;
        private UInt16 lastSentToAnyone;
        private double lastSentToAnyoneTime;
        private double lastWarningTime;

        public List<ServerEntityEvent> Events
        {
            get { return events; }
        }

        public List<ServerEntityEvent> UniqueEvents
        {
            get
            {
                // Plugins may retain and mutate this list. Once exposed, look up duplicates in the live list.
                uniqueEventsByEntity = null;
                return uniqueEvents;
            }
        }

        internal IReadOnlyList<ServerEntityEvent> UniqueEventHistory => uniqueEvents;

        internal bool HasUniqueEvents(Entity entity) => uniqueEventsByEntity?.ContainsKey(entity)
            ?? uniqueEvents.Any(ev => ev.Entity == entity);

        internal void RemoveUniqueEventsFor(Entity entity)
        {
            uniqueEvents.RemoveAll(ev => ev.Entity == entity);
            uniqueEventsByEntity?.Remove(entity);
        }

        internal void TruncateUniqueEvents(int count)
        {
            for (int i = uniqueEvents.Count - 1; i >= count && uniqueEventsByEntity != null; i--)
            {
                Entity entity = uniqueEvents[i].Entity;
                if (entity == null) { continue; }
                var bucket = uniqueEventsByEntity[entity];
                bucket.RemoveAt(bucket.Count - 1);
                if (bucket.Count == 0) { uniqueEventsByEntity.Remove(entity); }
            }
            uniqueEvents.RemoveRange(count, uniqueEvents.Count - count);
        }

        private class BufferedEvent
        {
            public readonly Client Sender;

            public readonly uint PluginContentPackageHash;

            public readonly UInt16 CharacterStateID;
            public readonly ReadWriteMessage Data;

            public readonly Character Character;

            public readonly IClientSerializable TargetEntity;

            public bool IsProcessed;

            /// <summary>
            /// Does the client need to be controlling a character for the server to consider the event valid?
            /// </summary>
            public bool RequireCharacter = true;

            public BufferedEvent(uint pluginContentPackageHash, Client sender, Character senderCharacter, UInt16 characterStateID, IClientSerializable targetEntity, ReadWriteMessage data)
            {
                this.PluginContentPackageHash = pluginContentPackageHash;
                this.Sender = sender;
                this.Character = senderCharacter;
                this.CharacterStateID = characterStateID;

                this.TargetEntity = targetEntity;

                this.Data = data;
            }
        }

        private readonly List<BufferedEvent> bufferedEvents;

        private UInt16 ID;

        private readonly GameServer server;

        private double lastEventCountHighWarning;
        
        public ServerEntityEventManager(GameServer server) 
        {
            events = new List<ServerEntityEvent>();

            this.server = server;

            bufferedEvents = new List<BufferedEvent>();

            uniqueEvents = new List<ServerEntityEvent>();

            lastWarningTime = -10.0;
        }

        /// <inheritdoc cref="NetworkMember.CreateEntityEvent"/>
        public void CreateEvent(IServerSerializable entity, NetEntityEvent.IData extraData = null, Option<uint> pluginContentPackageHash = default)
        {
            if (!ValidateEntity(entity)) { return; }

            var newEvent = new ServerEntityEvent(entity, id: (UInt16)(ID + 1), pluginContentPackageHash);
            if (extraData != null) newEvent.SetData(extraData);

            bool inGameClientsPresent = server.ConnectedClients.Any(c => c.InGame);

            //remove old events that have been sent to all clients, they are redundant now
            //  keep at least one event in the list (lastSentToAll == e.ID) so we can use it to keep track of the latest ID
            //  and events less than 15 seconds old to give disconnected clients a bit of time to reconnect without getting desynced
            if (GameMain.GameSession.RoundDuration > server.ServerSettings.RoundStartSyncDuration)
            {
                events.RemoveAll(e => 
                    (NetIdUtils.IdMoreRecent(lastSentToAll, e.ID) || !inGameClientsPresent) && 
                    e.CreateTime < Timing.TotalTime - server.ServerSettings.EventRemovalTime);
            }
            
            for (int i = events.Count - 1; i >= 0; i--)
            {
                //we already have an identical event that's waiting to be sent
                // -> no need to add a new one
                if (!events[i].Sent && events[i].IsDuplicate(newEvent)) return;
            }

            ID++;

            events.Add(newEvent);

            List<ServerEntityEvent> candidates = uniqueEvents;
            if (uniqueEventsByEntity != null && !uniqueEventsByEntity.TryGetValue(newEvent.Entity, out candidates))
            {
                candidates = new List<ServerEntityEvent>();
                uniqueEventsByEntity.Add(newEvent.Entity, candidates);
            }
            foreach (var candidate in candidates)
            {
                if (candidate.IsDuplicate(newEvent)) { return; }
            }

            var uniqueEvent = new ServerEntityEvent(entity, id: (UInt16)(uniqueEvents.Count + 1), pluginContentPackageHash);
            uniqueEvent.SetData(extraData);
            uniqueEvents.Add(uniqueEvent);
            if (uniqueEventsByEntity != null) { candidates.Add(uniqueEvent); }
        }

        /// <summary>
        /// Returns the number of seconds since the last event the client hasn't yet received was created - or, in other words, how many seconds the client is behind on the events.
        /// 0 if the client is up-to-date (received all the events the server has created).
        /// </summary>
        public float HowManySecondsClientIsBehind(Client client)
        {
            foreach (var ev in events)
            {
                if (NetIdUtils.IdMoreRecent(ev.ID, client.LastRecvEntityEventID))
                {
                    return (float)(Timing.TotalTime - ev.CreateTime);
                }
            }
            return 0.0f;
        }

        private bool CanDetachSpawn(Entity entity)
        {
            if (entity.GetType() == typeof(Item)) { return true; }
            if (entity is not Character character || !character.IsHuman || character.WasRemotePlayer ||
                character.IsDead || character.IsLoadedFromSave || character.ClientDisconnected ||
                character.Info is not { Character: null, CurrentOrders.Count: 0 } info ||
                (character.GetType() != typeof(Character) && character.GetType() != typeof(AICharacter)))
            {
                return false;
            }

            // An idle roster, reserve or campaign identity can be assigned again even
            // when the removed character has no connected owner at this instant.
            var session = GameMain.GameSession;
            if (session?.CrewManager == null ||
                session.CrewManager.GetCharacterInfos(includeReserveBench: true).Contains(info) ||
                (session.Campaign is MultiPlayerCampaign campaign && campaign.GetCharacterData(info) != null))
            {
                return false;
            }

            return server.Character != character &&
                !server.ConnectedClients.Any(c => c.Character == character || c.CharacterInfo == info);
        }

        // Keep replay slots and ordinary resends intact. Capture only known recipient-independent
        // payloads after teardown, and leave patched writers on the normal per-client path.
        private void DetachRemovedEntities()
        {
            if (Timing.TotalTime < nextReplayCleanup || uniqueEventsByEntity == null) { return; }

            // An exposed history, a live plugin or a patched writer may depend on the
            // original entity, recipient or write time. Leave its data in place.
            var source = HarmonyPatchTransactions.Active;
            if (source == null || source.IsUpdating) { return; }
            if (HarmonyPatchTransactions.LoadingPlugin || !PluginData.LoadedPluginData.IsEmpty ||
                PluginLoader.LoadedPlugins.Any())
            {
                nextReplayCleanup = Timing.TotalTime + 5.0;
                return;
            }
            long revision = source.Revision;
            bool canWriteSpawner = spawnerWriters.CanRun();
            bool canWriteStatus = statusWriter.CanRun();
            if (!canWriteSpawner && !canWriteStatus) { return; }
            int end = Math.Min(uniqueEvents.Count, replayCleanupIndex + 64);
            for (; replayCleanupIndex < end; replayCleanupIndex++)
            {
                var ev = uniqueEvents[replayCleanupIndex];
                if (ev.PluginContentPackageHash.IsSome()) { continue; }
                string description;
                if (canWriteSpawner && ev.Entity is EntitySpawner && ev.Serializable.GetType() == typeof(EntitySpawner) &&
                    ev.Data is EntitySpawner.SpawnOrRemove { Entity.Removed: true } data &&
                    // Removals only serialize the ID. Roster ownership matters for spawns.
                    (data is EntitySpawner.RemoveEntity || (data is EntitySpawner.SpawnEntity && CanDetachSpawn(data.Entity))))
                {
                    description = $"{(data is EntitySpawner.RemoveEntity ? "Remove" : "Create")} {data.Entity} ({data.ID})";
                }
                else if (canWriteStatus && ev.Entity is Item { Removed: true } target && target.GetType() == typeof(Item) &&
                    Item.IsStatusEvent(ev.Data))
                {
                    description = $"Status {target} ({ev.EntityID})";
                }
                else { continue; }

                var msg = new WriteOnlyMessage();
                try { ev.Write(msg, null); }
                catch (Exception) { continue; } // Keep the normal writer and its per-client error handling.
                if (source != HarmonyPatchTransactions.Active || source.IsUpdating || source.Revision != revision ||
                    uniqueEventsByEntity == null || replayCleanupIndex >= uniqueEvents.Count ||
                    uniqueEvents[replayCleanupIndex] != ev) { return; }

                var replay = new ServerEntityEvent.ReplayData(msg.Buffer[..msg.LengthBytes], description);
                if (ev.Entity is EntitySpawner)
                {
                    ev.SetData(replay);
                    continue;
                }

                // A direct status event also references the item through its target and index key.
                uniqueEvents[replayCleanupIndex] = new ServerEntityEvent(ev, replay);
                var bucket = uniqueEventsByEntity[ev.Entity];
                bucket.Remove(ev);
                if (bucket.Count == 0) { uniqueEventsByEntity.Remove(ev.Entity); }
            }
            if (replayCleanupIndex >= uniqueEvents.Count)
            {
                replayCleanupIndex = 0;
                nextReplayCleanup = Timing.TotalTime + 5.0;
            }
        }

        public void Update(List<Client> clients)
        {
            DetachRemovedEntities();
            foreach (BufferedEvent bufferedEvent in bufferedEvents)
            {
                if (bufferedEvent.Character == null || bufferedEvent.Character.IsDead)
                {
                    if (bufferedEvent.RequireCharacter)
                    {
                        bufferedEvent.IsProcessed = true;
                        continue;
                    }
                }

                //delay reading the events until the inputs for the corresponding frame have been processed

                //UNLESS the character is unconscious, in which case we'll read the messages immediately (because further inputs will be ignored)
                //atm the "give in" command is the only thing unconscious characters can do, other types of events are ignored
                if (bufferedEvent.Character != null &&
                    !bufferedEvent.Character.IsIncapacitated &&
                    NetIdUtils.IdMoreRecent(bufferedEvent.CharacterStateID, bufferedEvent.Character.LastProcessedID))
                {
                    DebugConsole.Log($"Delaying reading entity event sent by a client until the character state has been processed. Event's character state: {bufferedEvent.CharacterStateID}, last processed character state: {bufferedEvent.Character.LastProcessedID}");
                    continue;
                }

                long readStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    if (bufferedEvent.PluginContentPackageHash == VanillaEventHash)
                    {
                        ReadEvent(bufferedEvent.Data, bufferedEvent.TargetEntity, bufferedEvent.Sender);
                    }
                    else
                    {
                        PluginData.ReadServerEvent(bufferedEvent.PluginContentPackageHash, bufferedEvent.Data, bufferedEvent.TargetEntity, bufferedEvent.Sender);
                    }
                }
                catch (Exception e)
                {
                    string entityName = bufferedEvent.TargetEntity == null ? "null" : bufferedEvent.TargetEntity.ToString();
                    if (GameSettings.CurrentConfig.VerboseLogging)
                    {
                        string errorMsg = "Failed to read server event for entity \"" + entityName + "\"!";
                        GameServer.Log(errorMsg + "\n" + e.StackTrace.CleanupStackTrace(), ServerLog.MessageType.Error);
                        DebugConsole.ThrowError(errorMsg, e);
                    }
                    GameAnalyticsManager.AddErrorEventOnce("ServerEntityEventManager.Read:ReadFailed" + entityName,
                        GameAnalyticsManager.ErrorSeverity.Error,
                        "Failed to read server event for entity \"" + entityName + "\"!\n" + e.StackTrace.CleanupStackTrace());

                    // Buffered events are read outside the region measured by the DoS protection, so add the time spent on the failed event
                    // (throwing and logging exceptions is expensive) to the sender's processing time, to make clients that keep sending events
                    // that make the server throw get slowdown strikes and eventually be kicked.
                    if (bufferedEvent.Sender != null)
                    {
                        double elapsedSeconds = (System.Diagnostics.Stopwatch.GetTimestamp() - readStartTimestamp) / (double)System.Diagnostics.Stopwatch.Frequency;
                        server.DoSProtection.AddProcessingTime(bufferedEvent.Sender, TimeSpan.FromSeconds(elapsedSeconds));
                    }
                }

                bufferedEvent.IsProcessed = true;
            }

            //clients who are in-game and not in need of midround syncing
            var inGameClients = clients.FindAll(c => c.InGame && !c.NeedsMidRoundSync);
            if (inGameClients.Count > 0)
            {
                lastSentToAnyone = inGameClients[0].LastRecvEntityEventID;
                lastSentToAll = inGameClients[0].LastRecvEntityEventID;
                
                if (server.OwnerConnection != null)
                {
                    var owner = clients.Find(c => c.Connection == server.OwnerConnection);
                    if (owner != null)
                    {
                        lastSentToAll = owner.LastRecvEntityEventID;
                    }
                }
                inGameClients.ForEach(c =>
                {
                    if (NetIdUtils.IdMoreRecent(lastSentToAll, c.LastRecvEntityEventID)) { lastSentToAll = c.LastRecvEntityEventID; }
                    if (NetIdUtils.IdMoreRecent(c.LastRecvEntityEventID, lastSentToAnyone)) { lastSentToAnyone = c.LastRecvEntityEventID; }
                });
                lastSentToAnyoneTime = events.Find(e => e.ID == lastSentToAnyone)?.CreateTime ?? Timing.TotalTime;

                if (Timing.TotalTime - lastWarningTime > 5.0 && 
                    Timing.TotalTime - lastSentToAnyoneTime > 10.0 && 
                    GameMain.GameSession.RoundDuration > server.ServerSettings.RoundStartSyncDuration)
                {
                    lastWarningTime = Timing.TotalTime;
                    string warningMsg = $"WARNING: ServerEntityEventManager is lagging behind! Last sent id: {lastSentToAnyone}, latest create id: {ID}";
                    warningMsg += "\n" + GetHighEventCountsWarning(events, maxEventsToList: 3);
                    GameServer.Log(warningMsg, ServerLog.MessageType.ServerMessage);
                    events.ForEach(e => e.ResetCreateTime());
                    //TODO: reset clients if this happens, maybe do it if a majority are behind rather than all of them?
                }
                
                clients.Where(c => c.NeedsMidRoundSync).ForEach(c => { if (NetIdUtils.IdMoreRecent(lastSentToAll, c.FirstNewEventID)) lastSentToAll = (ushort)(c.FirstNewEventID - 1); });

                ServerEntityEvent firstEventToResend = events.Find(e => e.ID == (ushort)(lastSentToAll + 1));
                if (firstEventToResend != null &&
                    GameMain.GameSession.RoundDuration > server.ServerSettings.RoundStartSyncDuration &&
                    ((lastSentToAnyoneTime - firstEventToResend.CreateTime) > server.ServerSettings.OldReceivedEventKickTime || (Timing.TotalTime - firstEventToResend.CreateTime) > server.ServerSettings.OldEventKickTime))
                {
                    //  This event is 10 seconds older than the last one we've successfully sent,
                    //  kick everyone that hasn't received it yet, this is way too old
                    //  UNLESS the event was created when the client was still midround syncing,
                    //  in which case we'll wait until the timeout runs out before kicking the client
                    List<Client> toKick = inGameClients.FindAll(c => 
                        NetIdUtils.IdMoreRecent((UInt16)(lastSentToAll + 1), c.LastRecvEntityEventID) &&
                        (firstEventToResend.CreateTime > c.MidRoundSyncTimeOut || lastSentToAnyoneTime > c.MidRoundSyncTimeOut || Timing.TotalTime > c.MidRoundSyncTimeOut + 10.0));
                    toKick.ForEach(c =>
                        {
                            DebugConsole.NewMessage(c.Name + " was kicked because they were expecting a very old network event (" + (c.LastRecvEntityEventID + 1).ToString() + ")", Color.Red);
                            GameServer.Log(GameServer.ClientLogName(c) + " was kicked because they were expecting a very old network event ("
                                + (c.LastRecvEntityEventID + 1).ToString() +
                                " (created " + (Timing.TotalTime - firstEventToResend.CreateTime).ToString("0.##") + " s ago, " +
                                (lastSentToAnyoneTime - firstEventToResend.CreateTime).ToString("0.##") + " s older than last event sent to anyone)" +
                                " Events queued: " + events.Count + ", last sent to all: " + lastSentToAll, ServerLog.MessageType.Error);
                            server.DisconnectClient(c, PeerDisconnectPacket.WithReason(DisconnectReason.ExcessiveDesyncOldEvent));
                        }
                    );
                }

                if (events.Count > 0)
                {
                    //the client is waiting for an event that we don't have anymore
                    //(the ID they're expecting is smaller than the ID of the first event in our list)
                    List<Client> toKick = inGameClients.FindAll(c => NetIdUtils.IdMoreRecent(events[0].ID, (UInt16)(c.LastRecvEntityEventID + 1)));
                    toKick.ForEach(c =>
                    {
                        DebugConsole.NewMessage(c.Name + " was kicked because they were expecting a removed network event (" + (c.LastRecvEntityEventID + 1).ToString() + ", last available is " + events[0].ID.ToString() + ")", Color.Red);
                        GameServer.Log(GameServer.ClientLogName(c) + " was kicked because they were expecting a removed network event (" + (c.LastRecvEntityEventID + 1).ToString() + ", last available is " + events[0].ID.ToString() + ")", ServerLog.MessageType.Error);
                        server.DisconnectClient(c, PeerDisconnectPacket.WithReason(DisconnectReason.ExcessiveDesyncRemovedEvent));
                    });
                }
            }

            var timedOutClients = clients.FindAll(c => c.Connection != GameMain.Server.OwnerConnection && c.InGame && c.NeedsMidRoundSync && Timing.TotalTime > c.MidRoundSyncTimeOut);
            foreach (Client timedOutClient in timedOutClients)
            {
                GameServer.Log("Disconnecting client " + GameServer.ClientLogName(timedOutClient) + ". Syncing the client with the server took too long.", ServerLog.MessageType.Error);
                GameMain.Server.DisconnectClient(timedOutClient, PeerDisconnectPacket.WithReason(DisconnectReason.SyncTimeout));
            }

            bufferedEvents.RemoveAll(b => b.IsProcessed);
        }

        private void BufferEvent(BufferedEvent bufferedEvent)
        {
            if (bufferedEvents.Count > 512)
            {
                //should normally never happen

                //a client could potentially spam events with a much higher character state ID 
                //than the state of their character and/or stop sending character inputs,
                //so we'll drop some events to make sure no-one blows up our buffer
                DebugConsole.Log("Excessive amount of events in a client's event buffer. The client may be spamming events or their event IDs might be out of sync. Dropping events...");
                bufferedEvents.RemoveRange(0, 256);
            }

            bufferedEvents.Add(bufferedEvent);
        }

        /// <summary>
        /// Writes all the events that the client hasn't received yet into the outgoing message
        /// </summary>
        public void Write(in SegmentTableWriter<ServerNetSegment> segmentTable, Client client, IWriteMessage msg)
        {
            Write(segmentTable, client, msg, out _);
        }

        /// <summary>
        /// Writes all the events that the client hasn't received yet into the outgoing message
        /// </summary>
        public void Write(in SegmentTableWriter<ServerNetSegment> segmentTable, Client client, IWriteMessage msg, out List<NetEntityEvent> sentEvents)
        {
            var eventList = client.NeedsMidRoundSync ? uniqueEvents : events;
            var (start, count) = GetEventRangeToSync(client, eventList);
            if (count == 0)
            {
                sentEvents = new List<NetEntityEvent>();
                return;
            }

            // Serializers can create or prune events. Snapshot only what the packet's byte count can represent.
            int packetCount = Math.Min(count, byte.MaxValue);
            var eventsToSync = new List<NetEntityEvent>(packetCount);
            for (int i = 0; i < packetCount; i++) { eventsToSync.Add(eventList[start + i]); }

            //too many events for one packet
            //(normal right after a round has just started, don't show a warning if it's been less than 30 seconds)
            if (count > 200 && GameMain.GameSession != null && GameMain.GameSession.RoundDuration > 30.0)
            {
                if (!client.NeedsMidRoundSync && Timing.TotalTime > lastEventCountHighWarning + 2.0)
                {
                    Color color = count > 500 ? Color.Red : Color.Orange;
                    if (count < 300) { color = Color.Yellow; }
                    string warningMsg = "WARNING: event count very high: " + count;
                    warningMsg += "\n" + GetHighEventCountsWarning(eventList.Skip(start).Take(count), maxEventsToList: 3);
                    if (GameSettings.CurrentConfig.VerboseLogging)
                    {
                        GameServer.Log(warningMsg, ServerLog.MessageType.Error);
                    }
                    server.SendConsoleMessage(warningMsg, client, color);
                    DebugConsole.NewMessage(warningMsg, color);
                    lastEventCountHighWarning = Timing.TotalTime;
                }
            }

            if (client.NeedsMidRoundSync)
            {
                segmentTable.StartNewSegment(ServerNetSegment.EntityEventInitial);                
                msg.WriteUInt16(client.UnreceivedEntityEventCount);
                msg.WriteUInt16(client.FirstNewEventID);

                Write(msg, eventsToSync, out sentEvents, client);
            }
            else
            {
                segmentTable.StartNewSegment(ServerNetSegment.EntityEvent);
                Write(msg, eventsToSync, out sentEvents, client);
            }

            foreach (NetEntityEvent entityEvent in sentEvents)
            {
                (entityEvent as ServerEntityEvent).Sent = true;
                client.EntityEventLastSent[entityEvent.ID] = Lidgren.Network.NetTime.Now;
            }
        }

        private string GetHighEventCountsWarning(IEnumerable<NetEntityEvent> events, int maxEventsToList)
        {
            string warningMsg = string.Empty;

            var sortedEvents = events.GroupBy(e => e.Entity?.ToString() ?? (e.Data as ServerEntityEvent.ReplayData)?.Description ?? "null")
                .Select(e => new { e.Key, Value = e.First(), Count = e.Count() })
                .OrderByDescending(e => e.Count);

            int count = 1;
            foreach (var sortedEvent in sortedEvents)
            {
                Entity targetEntity = sortedEvent.Value.Entity;
                if (!warningMsg.IsNullOrEmpty()) { warningMsg += "\n"; }
                warningMsg += count + ". " + sortedEvent.Key + " x" + sortedEvent.Count;
                if (targetEntity?.ContentPackage != null && targetEntity.ContentPackage != ContentPackageManager.VanillaCorePackage)
                {
                    warningMsg += $" (content package: {targetEntity.ContentPackage.Name})";
                }
                count++;
                if (count > maxEventsToList) { break; }
            }

            return warningMsg;
        }

        /// <summary>
        /// Materialize the full vanilla result only for callers of the old API.
        /// </summary>
        private List<NetEntityEvent> GetEventsToSync(Client client)
        {
            var eventList = client.NeedsMidRoundSync ? uniqueEvents : events;
            var (start, count) = GetEventRangeToSync(client, eventList);
            var result = new List<NetEntityEvent>(count);
            for (int i = 0; i < count; i++) { result.Add(eventList[start + i]); }
            return result;
        }

        /// <summary>
        /// Returns the range of events eligible to be sent to this client.
        /// </summary>
        private (int Start, int Count) GetEventRangeToSync(Client client, List<ServerEntityEvent> eventList)
        {
            //find the index of the first event the client hasn't received
            int startIndex = eventList.Count;
            while (startIndex > 0 &&
                NetIdUtils.IdMoreRecent(eventList[startIndex - 1].ID, client.LastRecvEntityEventID))
            {
                startIndex--;
            }

            int end = client.NeedsMidRoundSync ? Math.Min(client.UnreceivedEntityEventCount, eventList.Count) : eventList.Count;
            for (int i = startIndex; i < end; i++)
            {
                //find the first event that hasn't been sent in roundtriptime or at all
                client.EntityEventLastSent.TryGetValue(eventList[i].ID, out double lastSent);

                float avgRoundtripTime = 0.01f; //TODO: reimplement client.Connection.AverageRoundtripTime
                float minInterval = Math.Max(avgRoundtripTime, (float)server.UpdateInterval.TotalSeconds * 2);

                if (lastSent > Lidgren.Network.NetTime.Now - Math.Min(minInterval, 0.5f))
                {
                    continue;
                }

                return (i, end - i);
            }

            return (0, 0);
        }

        public void InitClientMidRoundSync(Client client)
        {
            //no need for midround syncing if no events have been created,
            //or if the first created unique event is still in the event list
            if (uniqueEvents.Count == 0 || (events.Count > 0 && events[0].ID == uniqueEvents[0].ID))
            {
                client.UnreceivedEntityEventCount = 0;
                client.FirstNewEventID = 0;
                client.NeedsMidRoundSync = false;
            }
            else
            {
                //assume we can get at least 10 events per second through
                double midRoundSyncTimeOut = uniqueEvents.Count / 10 * server.UpdateInterval.TotalSeconds;
                midRoundSyncTimeOut = Math.Max(midRoundSyncTimeOut, server.ServerSettings.MinimumMidRoundSyncTimeout);

                client.UnreceivedEntityEventCount = (UInt16)uniqueEvents.Count;
                client.NeedsMidRoundSync = true;
                client.MidRoundSyncTimeOut = Timing.TotalTime + midRoundSyncTimeOut;

                //how many (unique) events the clients had missed before joining
                client.UnreceivedEntityEventCount = (UInt16)uniqueEvents.Count;
                //ID of the first event the client should read after they've done mid-round syncing
                //(after the client has been synced they'll switch their lastReceivedID 
                //to the one before this, and the EventManagers will start to function "normally")
                client.FirstNewEventID = (UInt16)(ID + 1);
                //the client won't receive the events before that ID, so they must not prevent creating new identical ones
                events.ForEach(e => e.Sent = true);
            }
        }

        /// <summary>
        /// Read the events from the message, ignoring ones we've already received
        /// </summary>
        public void Read(IReadMessage msg, Client sender = null)
        {
            msg.ReadPadBits();
            UInt16 firstEventID = msg.ReadUInt16();
            int eventCount = msg.ReadByte();

            for (int i = 0; i < eventCount; i++)
            {
                UInt16 thisEventID = (UInt16)(firstEventID + (UInt16)i);
                UInt16 entityID = msg.ReadUInt16();

                // 0 if vanilla, otherwise the hash of the content package
                uint pluginContentPackageHash = msg.ReadUInt32();
                int msgLength = (int)msg.ReadVariableUInt32();

                // check the length before allocating anything in case it's invalid
                if (msgLength < 0 || (long)msgLength * 8 > msg.LengthBits - msg.BitPosition)
                {
                    throw new MalformedDataException($"Received an entity event with an invalid length ({msgLength} bytes, {(msg.LengthBits - msg.BitPosition) / 8} bytes remaining in the message).");
                }

                if (entityID == Entity.NullEntityID)
                {
                    if (thisEventID == (UInt16)(sender.LastSentEntityEventID + 1)) sender.LastSentEntityEventID++;
                    continue;
                }

                IClientSerializable entity = Entity.FindEntityByID(entityID) as IClientSerializable;

                //skip the event if we've already received it
                if (thisEventID != (UInt16)(sender.LastSentEntityEventID + 1))
                {
                    if (GameSettings.CurrentConfig.VerboseLogging)
                    {
                        DebugConsole.NewMessage("Received msg " + thisEventID + ", expecting " + sender.LastSentEntityEventID, Color.Red);
                    }
                    msg.BitPosition += msgLength * 8;
                }
                else if (entity == null)
                {
                    //entity not found -> consider the event read and skip over it
                    //(can happen, for example, when a client uses a medical item repeatedly 
                    //and creates an event for it before receiving the event about it being removed)
                    if (GameSettings.CurrentConfig.VerboseLogging)
                    {
                        DebugConsole.NewMessage(
                            "Received msg " + thisEventID + ", entity " + entityID + " not found",
                            Microsoft.Xna.Framework.Color.Orange);
                    }
                    sender.LastSentEntityEventID++;
                    msg.BitPosition += msgLength * 8;
                }
                else
                {
                    if (GameSettings.CurrentConfig.VerboseLogging)
                    {
                        DebugConsole.NewMessage("Received msg " + thisEventID, Microsoft.Xna.Framework.Color.Green);
                    }

                    // the length includes the 2-byte character state ID so it must always be 2 or more
                    if (msgLength < 2)
                    {
                        throw new MalformedDataException($"Received an entity event with an invalid length ({msgLength} bytes).");
                    }

                    UInt16 characterStateID = msg.ReadUInt16();

                    ReadWriteMessage buffer = new ReadWriteMessage();
                    byte[] temp = msg.ReadBytes(msgLength - 2);
                    buffer.WriteBytes(temp, 0, msgLength - 2);
                    buffer.BitPosition = 0;
                    BufferEvent(
                        new BufferedEvent(pluginContentPackageHash, sender, sender.Character, characterStateID, entity, buffer)
                        {
                            //hull updates can be sent without a character to allow editing water and fire in spectator mode
                            RequireCharacter = entity is not Hull
                        });

                    sender.LastSentEntityEventID++;
                }
            }
        }

        protected override void WriteEvent(IWriteMessage buffer, NetEntityEvent entityEvent, Client recipient = null)
        {
            var serverEvent = entityEvent as ServerEntityEvent;
            if (serverEvent == null) return;

            serverEvent.Write(buffer, recipient);
        }

        protected void ReadEvent(IReadMessage buffer, INetSerializable entity, Client sender = null)
        {
            var clientEntity = entity as IClientSerializable;
            if (clientEntity == null) return;
            
            clientEntity.ServerEventRead(buffer, sender);
        }
        
        public void Clear()
        {
            ID = 0;
            events.Clear();

            bufferedEvents.Clear();

            lastSentToAll = 0;

            uniqueEvents.Clear();
            uniqueEventsByEntity?.Clear();
            replayCleanupIndex = 0;
            nextReplayCleanup = 0;

            foreach (Client c in server.ConnectedClients)
            {
                c.EntityEventLastSent.Clear();
                c.LastRecvEntityEventID = 0;
                c.LastSentEntityEventID = 0;
            }
        }
    }
}
