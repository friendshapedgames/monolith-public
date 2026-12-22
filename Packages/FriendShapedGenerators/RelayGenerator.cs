using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace FriendShapedGenerators;

/// <summary>
///     [Relay&lt;IProvider&gt;] on a partial class implements IProvider by forwarding every get-only property
///     to the nearest IProvider ancestor (via one CachedAncestor per provider).
///     A class can carry several [Relay] attributes, spread over any of its partial declarations.
/// </summary>
[Generator]
public sealed class RelayGenerator : IIncrementalGenerator
{
    // `1 = one type parameter; metadata names of generic types carry their arity
    private const string AttributeName = "SecretPlanGodot.Core.RelayAttribute`1";

    private static readonly DiagnosticDescriptor _unsupportedType = new(
        "FSRELAY001",
        "Unsupported [Relay] target",
        "[Relay] does not support nested or generic classes ('{0}')",
        "FriendShapedGenerators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor _conflictingProperty = new(
        "FSRELAY002",
        "Two [Relay] providers have the same property",
        "'{0}' is provided by both '{1}' and '{2}'. Remove one of the [Relay] attributes from '{3}'.",
        "FriendShapedGenerators",
        DiagnosticSeverity.Error,
        true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // RelayAttribute itself is ordinary code in SecretPlanGodot; it's found by name.
        // Only classes carrying [Relay] are ever looked at; Roslyn does the filtering cheaply.
        // This fires once per partial declaration that carries [Relay]; Build only answers for one of them.
        var outputs = context.SyntaxProvider.ForAttributeWithMetadataName(
                AttributeName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => Build(ctx))
            .Where(static x => x != null);

        context.RegisterSourceOutput(outputs, static (spc, x) =>
        {
            foreach (var error in x!.Errors)
            {
                var descriptor = error.Id == _conflictingProperty.Id ? _conflictingProperty : _unsupportedType;
                spc.ReportDiagnostic(Diagnostic.Create(descriptor, error.ToLocation(), error.MessageArgs.ToArray()));
            }

            if (x.Source != null)
            {
                spc.AddSource(x.HintName, x.Source);
            }
        });
    }

    // Returns plain strings (not symbols) so the incremental cache can compare by value
    private static RelayOutput? Build(GeneratorAttributeSyntaxContext ctx)
    {
        var type = (INamedTypeSymbol)ctx.TargetSymbol;
        var relayAttribute = ctx.SemanticModel.Compilation.GetTypeByMetadataName(AttributeName);

        // Every [Relay] on the class, from all of its partial declarations, in declaration order
        var relays = type.GetAttributes()
            .Where(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass?.OriginalDefinition, relayAttribute))
            .ToList();

        // Several declarations can carry [Relay], and each one triggers this. Only the declaration holding the
        // first [Relay] produces output, so the class gets one file and each diagnostic is reported once.
        var firstReference = relays.FirstOrDefault()?.ApplicationSyntaxReference;
        if (firstReference == null || firstReference.SyntaxTree != ctx.TargetNode.SyntaxTree ||
            !ctx.TargetNode.Span.Contains(firstReference.Span))
        {
            return null;
        }

        var hintName = $"{type.ToDisplayString()}.Relay.generated.cs";

        // Errors point at the class name rather than the whole declaration
        var location = ((ClassDeclarationSyntax)ctx.TargetNode).Identifier.GetLocation();

        if (type.ContainingType != null || type.IsGenericType)
        {
            var error = RelayError.At(location, _unsupportedType.Id, type.ToDisplayString());
            return new RelayOutput(hintName, null, new EquatableArray<RelayError>(new[] { error }));
        }

        // The same provider listed twice is harmless, so it's only relayed once
        var providers = relays
            .Select(a => a.AttributeClass?.TypeArguments.FirstOrDefault())
            .OfType<INamedTypeSymbol>()
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .ToList();

        if (providers.Count == 0)
        {
            return null;
        }

        var fq = SymbolDisplayFormat.FullyQualifiedFormat;

        // One CachedAncestor per provider. With a single provider the field keeps its original name, so classes
        // with one [Relay] generate exactly what they did before multiple relays were supported.
        var relayFields = providers.Count == 1
            ? new List<string> { "__relay" }
            : providers.Select((p, i) => FieldName(p, i, providers)).ToList();

        var errors = new List<RelayError>();
        // Property name -> index of the provider that relays it
        var relayedBy = new Dictionary<string, int>();
        var relayedProperties = new List<(IPropertySymbol Property, int ProviderIndex)>();

        for (var i = 0; i < providers.Count; i++)
        {
            var provider = providers[i];

            // Every get-only property on the interface and its bases, e.g. CoreState + WorldState
            var properties = provider.AllInterfaces.Add(provider)
                .SelectMany(it => it.GetMembers().OfType<IPropertySymbol>())
                .Where(p => p.GetMethod != null && p.SetMethod == null)
                // Skip anything the class (or a base class) already implements itself (e.g. World.WorldState)
                .Where(p => !DeclaresProperty(type, p.Name));

            foreach (var p in properties)
            {
                if (relayedBy.TryGetValue(p.Name, out var earlier))
                {
                    if (earlier != i)
                    {
                        // The first provider still relays it, so the class compiles and this is the only error
                        errors.Add(RelayError.At(location, _conflictingProperty.Id, p.Name,
                            providers[earlier].Name, provider.Name, type.Name));
                    }

                    continue;
                }

                relayedBy[p.Name] = i;
                relayedProperties.Add((p, i));
            }
        }

        var stringBuilder = new StringBuilder();
        stringBuilder.AppendLine(
            "// <auto-generated/>");
        stringBuilder.AppendLine(
            "#nullable enable");
        if (!type.ContainingNamespace.IsGlobalNamespace)
        {
            stringBuilder.AppendLine(
                $"namespace {type.ContainingNamespace.ToDisplayString()};");
        }

        stringBuilder.AppendLine();
        var providerNames = string.Join(", ", providers.Select(p => p.ToDisplayString(fq)));
        stringBuilder.AppendLine(
            $"partial class {type.Name} : {providerNames}");
        stringBuilder.AppendLine(
            "{");
        for (var i = 0; i < providers.Count; i++)
        {
            stringBuilder.AppendLine(
                providers.Count == 1
                    ? "    // One cached climb shared by every relayed property"
                    : $"    // One cached climb shared by every property relayed from {providers[i].Name}");
            stringBuilder.AppendLine(
                $"    private readonly global::SecretPlanGodot.Core.CachedAncestor<{providers[i].ToDisplayString(fq)}> {relayFields[i]} = new();");
        }

        foreach (var (p, i) in relayedProperties)
        {
            var t = p.Type.ToDisplayString(fq);
            stringBuilder.AppendLine();
            stringBuilder.AppendLine(
                $"    public {t} {p.Name} =>");
            stringBuilder.AppendLine(
                $"        {relayFields[i]}.GetOrNull(this)?.{p.Name} ?? global::SecretPlanGodot.Core.RelayFallback.Create<{t}>(this);");
        }

        stringBuilder.AppendLine("}");

        return new RelayOutput(hintName, stringBuilder.ToString(), new EquatableArray<RelayError>(errors.ToArray()));
    }

    /// <summary>
    ///     Names a provider's CachedAncestor field after the provider, e.g. __relay_IPopupHost. Falls back to the
    ///     provider's position if two providers share a simple name (from different namespaces).
    /// </summary>
    /// <param name="provider">The provider the field climbs to.</param>
    /// <param name="index">The provider's position among the class's relays.</param>
    /// <param name="providers">All of the class's providers.</param>
    private static string FieldName(INamedTypeSymbol provider, int index, List<INamedTypeSymbol> providers)
    {
        var sharesName = providers.Count(p => p.Name == provider.Name) > 1;
        return sharesName ? $"__relay_{provider.Name}_{index}" : $"__relay_{provider.Name}";
    }

    private static bool DeclaresProperty(INamedTypeSymbol type, string name)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            if (current.GetMembers(name).Any(m => m is IPropertySymbol))
            {
                return true;
            }
        }

        return false;
    }

    // Plain values instead of a Location: a Location holds its syntax tree, which changes on every edit and
    // would defeat the incremental cache. The Location is rebuilt in the sink.
    private sealed record RelayError(
        string Id,
        string FilePath,
        TextSpan SourceSpan,
        LinePositionSpan LineSpan,
        EquatableArray<string> MessageArgs)
    {
        public static RelayError At(Location location, string id, params string[] messageArgs)
        {
            return new RelayError(
                id,
                location.SourceTree?.FilePath ?? string.Empty,
                location.SourceSpan,
                location.GetLineSpan().Span,
                new EquatableArray<string>(messageArgs));
        }

        public Location ToLocation()
        {
            return Location.Create(FilePath, SourceSpan, LineSpan);
        }
    }

    private sealed record RelayOutput(string HintName, string? Source, EquatableArray<RelayError> Errors);
}
