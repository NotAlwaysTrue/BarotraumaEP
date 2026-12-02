// temporary in-memory: Client.HasPermission(ConsoleCommands) -> false for ProbeClient (no settings/permission file touched)
static void NoPermPost(Client __instance, ClientPermissions permission, ref bool __result) { if (__instance.Name == "ProbeClient" && permission == ClientPermissions.ConsoleCommands) __result = false; }
var mi = MethodBase.GetCurrentMethod().DeclaringType.GetMethods(BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Static).First(m => m.Name.Contains("NoPermPost"));
var h = new Harmony("probe.retest.noperm");
h.Patch(AccessTools.Method(typeof(Client), "HasPermission", new[]{ typeof(ClientPermissions) }), postfix: new HarmonyMethod(mi));
var c = GameMain.Server.ConnectedClients.First(x => x.Name == "ProbeClient");
return "patched; HasPermission(ConsoleCommands)=" + c.HasPermission(ClientPermissions.ConsoleCommands);
