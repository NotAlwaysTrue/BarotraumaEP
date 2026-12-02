using System;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace EPProbe
{
    /// <summary>
    /// Drop-in IDebugConsole for this mod. The stock plugin service prefixes every message with both the content package
    /// name and the assembly name ("[Pkg] [PkgClient] ..."); this one writes only the package prefix, formatted by the
    /// game's own helper (accent colour on the client). Commands are delegated to the stock service, so they are still
    /// unregistered automatically when the plugin unloads. Errors keep the exception, stack trace and console-open behaviour.
    /// </summary>
    internal sealed class SinglePrefixConsole : IDebugConsole
    {
        // GetService resolves the plugin from the calling assembly, which is this mod.
        private readonly IDebugConsole inner = PluginServiceProvider.GetService<IDebugConsole>();
        private ContentPackage package;

        private ContentPackage Package => package ??= PluginLoader.TryFindContentPackageForAssembly(typeof(SinglePrefixConsole).Assembly);

        public void NewMessage(string message, Color? color = null)
        {
            DebugConsole.NewMessage(DebugConsole.AddContentPackageInfoToMessage(message, Package), color);
        }

        public void ThrowError(string message, Exception exception = null)
        {
            DebugConsole.ThrowError(message, exception, Package);
        }

        public void AddWarning(string message)
        {
            DebugConsole.AddWarning(message, Package);
        }

#if SERVER
        public void RegisterCommand(string command, string helpMessage, CommandFlags flags,
            IDebugConsole.OnCommandExecutedDelegate onCommandExecuted,
            IDebugConsole.OnCommandExecutedByClientDelegate onCommandExecutedByClient = null,
            Func<string[][]> getValidArgs = null)
        {
            inner.RegisterCommand(command, helpMessage, flags, onCommandExecuted, onCommandExecutedByClient, getValidArgs);
        }
#else
        public void RegisterCommand(string command, string helpMessage, CommandFlags flags,
            IDebugConsole.OnCommandExecutedDelegate onCommandExecuted, Func<string[][]> getValidArgs = null)
        {
            inner.RegisterCommand(command, helpMessage, flags, onCommandExecuted, getValidArgs);
        }
#endif

        public void StartTestMaps(string fixedSeed = null, int? amount = null,
            Action<string, Map, CampaignMode> onMapGenerated = null, Action onBatchFinished = null)
        {
            inner.StartTestMaps(fixedSeed, amount, onMapGenerated, onBatchFinished);
        }

        public void DeregisterCommand(string command)
        {
            inner.DeregisterCommand(command);
        }
    }
}
