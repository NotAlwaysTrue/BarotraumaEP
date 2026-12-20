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

public class PluginAbiPreflightTests
{
    [Theory]
    [InlineData("2b992333-cb69-4d78-bf35-6e86c7f87afc", false)]
    [InlineData("f59aad75-5754-4ee0-9f99-34e72d3ee36a", false)]
    [InlineData("5331b7af-c733-446d-b712-d3635d982d66", false)]
    [InlineData("5f5d7645-3862-4439-ab67-8a81b91aebeb", true)]
    [InlineData("18f49681-ad3b-4426-a083-3aeecda271be", true)]
    [InlineData("c77f6711-dc63-4f78-ba72-c5812360301e", true)]
    public void OnlyThePriorityPrefixIsCovered(string id, bool server)
    {
        using var module = CreatePlugin(server, new Guid(id));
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
    [InlineData("unknown", ClientAbi.Disposition.Required)]
    [InlineData("signature", ClientAbi.Disposition.Required)]
    [InlineData("otherField", ClientAbi.Disposition.Required)]
    [InlineData("otherPlugin", ClientAbi.Disposition.Required)]
    [InlineData("optional", ClientAbi.Disposition.Optional)]
    [InlineData("missingMethod", ClientAbi.Disposition.Required)]
    public void ChecksRealMemberRefs(string scenario, object expected)
    {
        Guid id = scenario == "unknown" ? Guid.NewGuid() : new Guid("2b992333-cb69-4d78-bf35-6e86c7f87afc");
        using var module = CreatePlugin(false, id);
        var method = module.Types.Last().Methods.Single();
        var field = (FieldReference)method.Body.Instructions[0].Operand;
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

    [Fact]
    public void CannotConfirmRemovalWhenExpectedPrefixWasNeverInstalled()
    {
        using var module = CreatePlugin(false, new Guid("2b992333-cb69-4d78-bf35-6e86c7f87afc"));
        using var stream = new MemoryStream();
        module.Write(stream);
        stream.Position = 0;
        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            var plugin = context.LoadFromStream(stream);
            Assert.False(Client::Barotrauma.Plugins.LuaCsCompatibility.DisableUpdatePriority(plugin, required: true));
        }
        finally
        {
            context.Unload();
        }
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
        var method = new MethodDefinition(name, MethodAttributes.Static, module.TypeSystem.Boolean);
        type.Methods.Add(method);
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
