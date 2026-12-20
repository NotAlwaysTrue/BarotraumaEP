extern alias Client;
extern alias Server;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;
using ClientAbi = Client::Barotrauma.Plugins.PluginAbiPreflight;
using ServerAbi = Server::Barotrauma.Plugins.PluginAbiPreflight;

namespace TestProject;

// The integration cases install a process-wide Harmony transaction hook.
[CollectionDefinition("Plugin ABI", DisableParallelization = true)]
public sealed class PluginAbiCollection { }

[Collection("Plugin ABI")]
public class PluginAbiPreflightTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyThePriorityPrefixIsCovered(bool server)
    {
        using var module = CreatePlugin(server, Guid.NewGuid());
        var service = module.Types.Last();
        var prefix = service.Methods.Single();
        var field = (FieldReference)prefix.Body.Instructions[0].Operand;
        // Both methods use exactly the same token. Scanning must continue after the prefix.
        AddCaller(service, "OtherCaller", field);
        var uses = Scan(module, server, true);
        Assert.Equal(new[] { ClientAbi.Disposition.DisableLuaCsUpdatePriority, ClientAbi.Disposition.Required }, uses);
    }

    [Theory]
    [InlineData("known", ClientAbi.Disposition.DisableLuaCsUpdatePriority)]
    [InlineData("extra", ClientAbi.Disposition.Required)]
    [InlineData("recompiled", ClientAbi.Disposition.DisableLuaCsUpdatePriority)]
    [InlineData("notPrefix", ClientAbi.Disposition.Required)]
    [InlineData("wrongTarget", ClientAbi.Disposition.Required)]
    [InlineData("public", ClientAbi.Disposition.Required)]
    [InlineData("signature", ClientAbi.Disposition.Required)]
    [InlineData("otherField", ClientAbi.Disposition.Required)]
    [InlineData("otherPlugin", ClientAbi.Disposition.Required)]
    [InlineData("optional", ClientAbi.Disposition.Optional)]
    [InlineData("missingMethod", ClientAbi.Disposition.Required)]
    public void ChecksRealMemberRefs(string scenario, object expected)
    {
        using var module = CreatePlugin(false, Guid.NewGuid());
        var method = module.Types.Last().Methods.Single();
        var field = (FieldReference)method.Body.Instructions[0].Operand;
        if (scenario == "recompiled") { module.Assembly.Name.Version = new Version(3, 7, 1, 0); }
        if (scenario == "notPrefix") { method.CustomAttributes.Clear(); }
        if (scenario == "wrongTarget") { method.CustomAttributes[1].ConstructorArguments[1] = new CustomAttributeArgument(module.TypeSystem.String, "Other"); }
        if (scenario == "public") { method.IsPublic = true; }
        if (scenario == "signature") { method.Parameters.RemoveAt(1); }
        if (scenario == "otherField") { field.Name = "anotherMissingField"; }
        if (scenario == "otherPlugin") { module.Assembly.Name.Name = "OtherPlugin"; }
        if (scenario == "missingMethod")
        {
            var call = new MethodReference("MissingMethod", module.TypeSystem.Void, field.DeclaringType);
            method.Body.Instructions.Clear();
            var il = method.Body.GetILProcessor();
            il.Emit(OpCodes.Call, call);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
        }
        if (scenario == "optional")
        {
            var ctor = typeof(System.Reflection.AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
            var attribute = new CustomAttribute(module.ImportReference(ctor));
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, "ProjectEP.OptionalGameMember"));
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, field.FullName));
            module.Assembly.CustomAttributes.Add(attribute);
        }

        Assert.Equal(expected, Assert.Single(Scan(module, false, scenario != "extra")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequiresObservedRegistrationAndPreservesOtherOwners(bool register)
    {
        using var transactions = new Client::Barotrauma.Plugins.HarmonyPatchTransactions();
        using var module = CreatePlugin(false, Guid.NewGuid());
        using var stream = new MemoryStream();
        module.Write(stream);
        stream.Position = 0;
        var context = new AssemblyLoadContext(null, isCollectible: true);
        var owner = new HarmonyLib.Harmony("LuaCsForBarotrauma.UpdatePriority");
        var other = new HarmonyLib.Harmony("EP.Tests.Priority");
        var target = typeof(Client::Barotrauma.MapEntity).GetMethod("UpdateAll")!;
        try
        {
            var plugin = context.LoadFromStream(stream);
            var prefix = plugin.GetType("Barotrauma.LuaCs.UpdatePriorityService")!.GetMethod("MapEntity_UpdateAll_Pre",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            bool loaded = Client::Barotrauma.Plugins.LuaCsCompatibility.InitializePlugin(plugin, required: true, () =>
            {
                other.Patch(target, prefix: new HarmonyLib.HarmonyMethod(typeof(PluginAbiPreflightTests), nameof(IndependentPrefix)));
                if (register) { owner.Patch(target, prefix: new HarmonyLib.HarmonyMethod(prefix)); }
                var current = HarmonyLib.Harmony.GetPatchInfo(target).Prefixes;
                Assert.DoesNotContain(current, p => p.owner == owner.Id);
                Assert.Contains(current, p => p.owner == other.Id);
            });
            Assert.Equal(register, loaded);
            // Unverified loads roll back all other registrations made in the same transaction.
            Assert.Equal(register, HarmonyLib.Harmony.GetPatchInfo(target)?.Prefixes.Any(p => p.owner == other.Id) == true);
        }
        finally
        {
            other.UnpatchSelf();
            owner.UnpatchSelf();
            context.Unload();
        }
    }

    private static void IndependentPrefix() { }

    [Fact]
    public void DirectReferenceToPrefixIsNotCoveredByHarmony()
    {
        using var module = CreatePlugin(false, Guid.NewGuid());
        var service = module.Types.Last();
        var prefix = service.Methods.Single();
        var direct = new MethodDefinition("UsePrefix", MethodAttributes.Static, module.TypeSystem.Void);
        service.Methods.Add(direct);
        var il = direct.Body.GetILProcessor();
        il.Emit(OpCodes.Ldftn, prefix);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        Assert.Contains(ClientAbi.Disposition.Required, Scan(module, false, true));
    }

    private static ClientAbi.Disposition[] Scan(ModuleDefinition module, bool server, bool isMain)
    {
        // Re-read emitted metadata so the runtime and Cecil see the same MemberRef tokens.
        using var stream = new MemoryStream();
        module.Write(stream);
        stream.Position = 0;
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            var plugin = context.LoadFromStream(stream);
            stream.Position = 0;
            using var metadata = ModuleDefinition.ReadModule(stream);
            return server
                ? ServerAbi.FindMissingGameMembers(metadata, plugin, isMain).Select(use => (ClientAbi.Disposition)use.Handling).ToArray()
                : ClientAbi.FindMissingGameMembers(metadata, plugin, isMain).Select(use => use.Handling).ToArray();
        }
        finally
        {
            context.Unload();
        }
    }

    private static ModuleDefinition CreatePlugin(bool server, Guid id)
    {
        string name = "LuaCsForBarotraumaPlugin" + (server ? "Server" : "Client");
        var module = ModuleDefinition.CreateModule(name, ModuleKind.Dll);
        module.Mvid = id;
        var service = new TypeDefinition("Barotrauma.LuaCs", "UpdatePriorityService", TypeAttributes.Class, module.TypeSystem.Object);
        module.Types.Add(service);
        var entity = module.ImportReference(server ? typeof(Server::Barotrauma.MapEntity) : typeof(Client::Barotrauma.MapEntity));
        var list = module.ImportReference(server ? typeof(List<Server::Barotrauma.Gap>) : typeof(List<Client::Barotrauma.Gap>));
        AddCaller(service, "MapEntity_UpdateAll_Pre", new FieldReference("gapUpdateList", list, entity));
        return module;
    }

    private static void AddCaller(TypeDefinition type, string name, FieldReference field)
    {
        var module = type.Module;
        var method = new MethodDefinition(name, MethodAttributes.Private | MethodAttributes.Static, module.TypeSystem.Boolean);
        type.Methods.Add(method);
        var marker = typeof(HarmonyLib.HarmonyPrefix).GetConstructor(Type.EmptyTypes)!;
        method.CustomAttributes.Add(new CustomAttribute(module.ImportReference(marker)));
        var target = typeof(HarmonyLib.HarmonyPatch).GetConstructor([typeof(Type), typeof(string)])!;
        var patch = new CustomAttribute(module.ImportReference(target));
        patch.ConstructorArguments.Add(new CustomAttributeArgument(module.ImportReference(typeof(Type)), field.DeclaringType));
        patch.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, "UpdateAll"));
        method.CustomAttributes.Add(patch);
        method.Parameters.Add(new ParameterDefinition(module.TypeSystem.Single));
        method.Parameters.Add(new ParameterDefinition(new TypeReference("Barotrauma", "Camera", module, field.DeclaringType.Scope)));
        var il = method.Body.GetILProcessor();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }
}
