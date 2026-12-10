using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Barotrauma.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SimulationGuiAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor WrongThread = new(
        "EP0035", "GUI access in a simulation callback",
        "Simulation method '{0}' directly accesses main-thread API '{1}'",
        "Threading", DiagnosticSeverity.Error, isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(WrongThread);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(compilation =>
        {
            var marker = compilation.Compilation.GetTypeByMetadataName("Barotrauma.SimulationThreadAttribute");
            if (marker == null) { return; }
            compilation.RegisterOperationBlockStartAction(block =>
            {
                if (block.OwningSymbol is not IMethodSymbol method) { return; }
                foreach (var attribute in method.GetAttributes())
                {
                    if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, marker)) { continue; }
                    block.RegisterOperationAction(op => Check(op, method), OperationKind.Invocation,
                        OperationKind.ObjectCreation, OperationKind.SimpleAssignment);
                    break;
                }
            });
        });
    }

    private static void Check(OperationAnalysisContext context, IMethodSymbol caller)
    {
        // A lambda passed to a dispatcher runs on the dispatcher's owner.
        for (var parent = context.Operation.Parent; parent != null; parent = parent.Parent)
        {
            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation) { return; }
        }
        ISymbol? target = context.Operation switch
        {
            IInvocationOperation call => call.TargetMethod,
            IObjectCreationOperation create => create.Constructor,
            ISimpleAssignmentOperation { Target: IMemberReferenceOperation member } => member.Member,
            _ => null
        };
        for (var type = target?.ContainingType; type != null; type = type.BaseType)
        {
            if (type.ToDisplayString() is "Barotrauma.GUIComponent" or "Barotrauma.RectTransform" or "Barotrauma.GUI"
                or "Microsoft.Xna.Framework.Graphics.GraphicsDevice" or "Microsoft.Xna.Framework.Graphics.SpriteBatch")
            {
                context.ReportDiagnostic(Diagnostic.Create(WrongThread, context.Operation.Syntax.GetLocation(),
                    caller.Name, target!.ToDisplayString()));
                return;
            }
        }
    }
}
