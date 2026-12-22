using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace FriendShapedGenerators;

/// <summary>
///     [NetMessage(id)] and [NetSerializable] on a partial struct implement INetMessage / INetSerializable from
///     FriendShapedMultiplayer: a Write method and a static Read method covering every public field and settable/init
///     property, in declaration order.
/// </summary>
[Generator]
public sealed class NetSerializerGenerator : IIncrementalGenerator
{
    // The attributes are ordinary code in FriendShapedMultiplayer; they're found by name
    private const string Ns = "FriendShapedMultiplayer.Messages";
    private const string MessageAttributeName = Ns + ".NetMessageAttribute";
    private const string SerializableAttributeName = Ns + ".NetSerializableAttribute";
    private const string MaxLengthAttributeName = Ns + ".NetMaxLengthAttribute";
    private const string IgnoreAttributeName = Ns + ".NetIgnoreAttribute";
    private const string SerializableInterfaceName = Ns + ".INetSerializable`1";

    private const string CoreAssemblyName = "FriendShapedMultiplayer";
    private const int FirstGameMessageId = 1000;

    private const string WriterType = "global::" + Ns + ".NetWriter";
    private const string ReaderType = "global::" + Ns + ".NetReader";

    private static readonly SymbolDisplayFormat _typeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly DiagnosticDescriptor _badShape = new(
        "FSNET001",
        "Unsupported [NetMessage]/[NetSerializable] target",
        "'{0}' must be a partial struct that is not nested, generic or a ref struct",
        "FriendShapedGenerators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor _unsupportedMember = new(
        "FSNET002",
        "Member type can't be sent over the network",
        "'{0}' has type '{1}', which can't be serialized. Use a primitive, string, enum, array, List<T>, nullable " +
        "value type or a [NetSerializable] struct, or mark the member [NetIgnore].",
        "FriendShapedGenerators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor _reservedId = new(
        "FSNET003",
        "Message id is reserved",
        "Message id {0} on '{1}' is reserved for FriendShapedMultiplayer; game messages use {2} and up",
        "FriendShapedGenerators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor _duplicateId = new(
        "FSNET004",
        "Duplicate message id",
        "Message id {0} is used by more than one message: {1}",
        "FriendShapedGenerators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor _readonlyField = new(
        "FSNET005",
        "Readonly field can't be deserialized",
        "'{0}' is a readonly field, which Read can't assign. Make it an init-only property instead.",
        "FriendShapedGenerators",
        DiagnosticSeverity.Error,
        true);

    private static readonly Dictionary<string, DiagnosticDescriptor> _descriptors = new[]
    {
        _badShape, _unsupportedMember, _reservedId, _duplicateId, _readonlyField
    }.ToDictionary(d => d.Id);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var messages = context.SyntaxProvider.ForAttributeWithMetadataName(
            MessageAttributeName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => Build(ctx, true));

        var serializables = context.SyntaxProvider.ForAttributeWithMetadataName(
            SerializableAttributeName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => Build(ctx, false));

        context.RegisterSourceOutput(messages, static (spc, model) => Emit(spc, model));
        context.RegisterSourceOutput(serializables, static (spc, model) => Emit(spc, model));

        // Id rules need every message in the assembly at once
        var assemblyName = context.CompilationProvider.Select(static (c, _) => c.AssemblyName ?? string.Empty);
        context.RegisterSourceOutput(messages.Collect().Combine(assemblyName),
            static (spc, input) => ReportIdProblems(spc, input.Left, input.Right));
    }

    private static TypeModel Build(GeneratorAttributeSyntaxContext ctx, bool isMessage)
    {
        var type = (INamedTypeSymbol)ctx.TargetSymbol;
        var declaration = (TypeDeclarationSyntax)ctx.TargetNode;
        var nameLocation = LocationInfo.From(declaration.Identifier.GetLocation());
        var attribute = ctx.Attributes[0];
        var attributeLocation = attribute.ApplicationSyntaxReference is { } reference
            ? LocationInfo.From(reference.GetSyntax().GetLocation())
            : nameLocation;

        var messageId = -1;
        var delivery = 0;
        var authority = 0;
        if (isMessage)
        {
            if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is ushort id)
            {
                messageId = id;
            }

            foreach (var named in attribute.NamedArguments)
            {
                if (named.Key == "Delivery" && named.Value.Value is { } deliveryValue)
                {
                    delivery = System.Convert.ToInt32(deliveryValue);
                }

                if (named.Key == "From" && named.Value.Value is { } fromValue)
                {
                    authority = System.Convert.ToInt32(fromValue);
                }
            }
        }

        var diagnostics = new List<DiagnosticInfo>();
        var isPartial = declaration.Modifiers.Any(SyntaxKind.PartialKeyword);
        if (type.TypeKind != TypeKind.Struct || !isPartial || type.ContainingType != null || type.IsGenericType ||
            type.IsRefLikeType)
        {
            diagnostics.Add(new DiagnosticInfo(_badShape.Id, nameLocation, Args(type.ToDisplayString())));
            return TypeModel.Failed(type, isMessage, messageId, attributeLocation, diagnostics);
        }

        var write = new CodeBuilder(2);
        var read = new CodeBuilder(2);
        var initializers = new List<string>();
        var index = 0;

        foreach (var member in type.GetMembers())
        {
            if (!TryGetSerializedMember(member, diagnostics, out var memberType, out var nullable))
            {
                continue;
            }

            var memberName = Escape(member.Name);
            var maxLength = GetMaxLength(member);
            var local = $"__v{index++}";

            read.Line($"{memberType.ToDisplayString(_typeFormat)} {local};");
            var error = EmitWrite(write, memberType, $"this.{memberName}", nullable, maxLength, 0) ??
                        EmitRead(read, memberType, local, nullable, maxLength, 0);
            if (error != null)
            {
                var location = member.Locations.FirstOrDefault() is { } l ? LocationInfo.From(l) : nameLocation;
                diagnostics.Add(new DiagnosticInfo(_unsupportedMember.Id, location,
                    Args($"{type.Name}.{member.Name}", error)));
                continue;
            }

            initializers.Add($"{memberName} = {local}");
        }

        return new TypeModel(
            type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString(),
            type.Name,
            type.ToDisplayString(),
            type.IsRecord ? "record struct" : "struct",
            type.IsReadOnly,
            isMessage,
            messageId,
            delivery,
            authority,
            write.ToString(),
            read.ToString(),
            string.Join(", ", initializers),
            new EquatableArray<DiagnosticInfo>(diagnostics.ToArray()),
            attributeLocation);
    }

    private static bool TryGetSerializedMember(ISymbol member, List<DiagnosticInfo> diagnostics,
        out ITypeSymbol type, out bool nullable)
    {
        type = null!;
        nullable = false;

        // Not filtering on IsImplicitlyDeclared: positional record properties (PeerId.Value) count as implicit.
        // Compiler backing fields are private, so the accessibility check already excludes them.
        if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public ||
            HasAttribute(member, IgnoreAttributeName))
        {
            return false;
        }

        switch (member)
        {
            case IFieldSymbol { IsConst: false } field:
                if (field.IsReadOnly)
                {
                    var location = field.Locations.FirstOrDefault();
                    if (location != null)
                    {
                        diagnostics.Add(new DiagnosticInfo(_readonlyField.Id, LocationInfo.From(location),
                            Args($"{field.ContainingType.Name}.{field.Name}")));
                    }

                    return false;
                }

                type = field.Type;
                nullable = field.NullableAnnotation == NullableAnnotation.Annotated;
                return true;

            // Getter-only and computed properties (like PeerId.IsHost) aren't data, so they're skipped quietly
            case IPropertySymbol
            {
                IsIndexer: false, GetMethod: not null, SetMethod.DeclaredAccessibility: Accessibility.Public
            } property when property.ExplicitInterfaceImplementations.IsEmpty:
                type = property.Type;
                nullable = property.NullableAnnotation == NullableAnnotation.Annotated;
                return true;

            default:
                return false;
        }
    }

    /// <returns>An error describing the unsupported type, or null on success.</returns>
    private static string? EmitWrite(CodeBuilder code, ITypeSymbol type, string expression, bool nullable,
        int? maxLength, int depth)
    {
        if (TryGetPrimitive(type, out var primitive))
        {
            code.Line($"writer.Write{primitive}({expression});");
            return null;
        }

        switch (type)
        {
            case { SpecialType: SpecialType.System_String }:
                code.Line(nullable
                    ? $"writer.WriteNullableString({expression});"
                    : $"writer.WriteString({expression});");
                return null;

            case INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying }:
                code.Line(IsUnsigned(underlying)
                    ? $"writer.WriteUInt64((ulong){expression});"
                    : $"writer.WriteInt64((long){expression});");
                return null;

            case INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableValue:
            {
                var inner = nullableValue.TypeArguments[0];
                var local = $"__n{depth}";
                code.Line($"writer.WriteBool({expression}.HasValue);");
                code.Line($"if ({expression}.HasValue)");
                code.Open();
                code.Line($"var {local} = {expression}.GetValueOrDefault();");
                var error = EmitWrite(code, inner, local, false, null, depth + 1);
                code.Close();
                return error;
            }

            case IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte }:
                code.Line(nullable
                    ? $"writer.WriteNullableBytes({expression});"
                    : $"writer.WriteBytes({expression});");
                return null;
        }

        if (TryGetCollection(type, out var element, out var elementNullable, out var countMember))
        {
            var collection = $"__c{depth}";
            var item = $"__e{depth}";
            code.Open();
            code.Line($"var {collection} = {expression};");
            code.Line(nullable
                ? $"writer.WriteNullableCount({collection}?.{countMember});"
                : $"writer.WriteCount({collection}?.{countMember} ?? 0);");
            code.Line($"if ({collection} != null)");
            code.Open();
            code.Line($"foreach (var {item} in {collection})");
            code.Open();
            var error = EmitWrite(code, element, item, elementNullable, null, depth + 1);
            code.Close();
            code.Close();
            code.Close();
            return error;
        }

        if (IsSerializableStruct(type))
        {
            code.Line($"{expression}.Write(writer);");
            return null;
        }

        return type.ToDisplayString();
    }

    /// <returns>An error describing the unsupported type, or null on success.</returns>
    private static string? EmitRead(CodeBuilder code, ITypeSymbol type, string target, bool nullable,
        int? maxLength, int depth)
    {
        var max = maxLength?.ToString() ?? string.Empty;

        if (TryGetPrimitive(type, out var primitive))
        {
            code.Line($"{target} = reader.Read{primitive}();");
            return null;
        }

        switch (type)
        {
            case { SpecialType: SpecialType.System_String }:
                code.Line(nullable
                    ? $"{target} = reader.ReadNullableString({max});"
                    : $"{target} = reader.ReadString({max});");
                return null;

            case INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying }:
                code.Line(IsUnsigned(underlying)
                    ? $"{target} = ({type.ToDisplayString(_typeFormat)})reader.ReadUInt64();"
                    : $"{target} = ({type.ToDisplayString(_typeFormat)})reader.ReadInt64();");
                return null;

            case INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableValue:
            {
                var inner = nullableValue.TypeArguments[0];
                var local = $"__n{depth}";
                code.Line("if (reader.ReadBool())");
                code.Open();
                code.Line($"{inner.ToDisplayString(_typeFormat)} {local};");
                var error = EmitRead(code, inner, local, false, null, depth + 1);
                code.Line($"{target} = {local};");
                code.Close();
                code.Line("else");
                code.Open();
                code.Line($"{target} = null;");
                code.Close();
                return error;
            }

            case IArrayTypeSymbol { Rank: 1, ElementType.SpecialType: SpecialType.System_Byte }:
                code.Line(nullable
                    ? $"{target} = reader.ReadNullableBytes({max});"
                    : $"{target} = reader.ReadBytes({max});");
                return null;
        }

        if (TryGetCollection(type, out var element, out var elementNullable, out _))
        {
            var count = $"__count{depth}";
            var list = $"__list{depth}";
            var item = $"__e{depth}";
            var i = $"__i{depth}";
            var elementType = element.ToDisplayString(_typeFormat);
            var finish = type is IArrayTypeSymbol ? $"{list}.ToArray()" : list;

            code.Open();
            code.Line(nullable
                ? $"var {count} = reader.ReadNullableCount({max});"
                : $"var {count} = reader.ReadCount({max});");
            if (nullable)
            {
                code.Line($"if ({count} < 0)");
                code.Open();
                code.Line($"{target} = null;");
                code.Close();
                code.Line("else");
                code.Open();
            }

            // A List rather than an array even for array members: `new T[n]` is the wrong syntax when T is an array
            code.Line($"var {list} = new global::System.Collections.Generic.List<{elementType}>({count});");
            code.Line($"for (var {i} = 0; {i} < {count} && !reader.Failed; {i}++)");
            code.Open();
            code.Line($"{elementType} {item};");
            var error = EmitRead(code, element, item, elementNullable, null, depth + 1);
            code.Line($"{list}.Add({item});");
            code.Close();
            code.Line($"{target} = {finish};");
            if (nullable)
            {
                code.Close();
            }

            code.Close();
            return error;
        }

        if (IsSerializableStruct(type))
        {
            code.Line($"{target} = {type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.Read(ref reader);");
            return null;
        }

        return type.ToDisplayString();
    }

    private static bool TryGetPrimitive(ITypeSymbol type, out string name)
    {
        name = type.SpecialType switch
        {
            SpecialType.System_Boolean => "Bool",
            SpecialType.System_Byte => "Byte",
            SpecialType.System_SByte => "SByte",
            SpecialType.System_Int16 => "Int16",
            SpecialType.System_UInt16 => "UInt16",
            SpecialType.System_Int32 => "Int32",
            SpecialType.System_UInt32 => "UInt32",
            SpecialType.System_Int64 => "Int64",
            SpecialType.System_UInt64 => "UInt64",
            SpecialType.System_Single => "Single",
            SpecialType.System_Double => "Double",
            _ => string.Empty
        };
        return name.Length > 0;
    }

    private static bool TryGetCollection(ITypeSymbol type, out ITypeSymbol element, out bool elementNullable,
        out string countMember)
    {
        switch (type)
        {
            case IArrayTypeSymbol { Rank: 1 } array:
                element = array.ElementType;
                elementNullable = array.ElementNullableAnnotation == NullableAnnotation.Annotated;
                countMember = "Length";
                return true;

            case INamedTypeSymbol { IsGenericType: true } named
                when named.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.List<T>":
                element = named.TypeArguments[0];
                elementNullable = named.TypeArgumentNullableAnnotations[0] == NullableAnnotation.Annotated;
                countMember = "Count";
                return true;

            default:
                element = null!;
                elementNullable = false;
                countMember = string.Empty;
                return false;
        }
    }

    private static bool IsSerializableStruct(ITypeSymbol type)
    {
        // The attribute covers types in this compilation (whose generated interface we can't see yet); the interface
        // covers types from referenced assemblies and hand-written implementations
        return HasAttribute(type, SerializableAttributeName) || HasAttribute(type, MessageAttributeName) ||
               type.AllInterfaces.Any(i =>
                   i.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ==
                   "global::" + SerializableInterfaceName.Replace("`1", "<TSelf>") &&
                   SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], type));
    }

    private static bool IsUnsigned(ITypeSymbol type)
    {
        return type.SpecialType is SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_UInt32
            or SpecialType.System_UInt64;
    }

    private static int? GetMaxLength(ISymbol member)
    {
        var attribute = member.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == MaxLengthAttributeName);
        return attribute?.ConstructorArguments.FirstOrDefault().Value as int?;
    }

    private static bool HasAttribute(ISymbol symbol, string metadataName)
    {
        return symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == metadataName);
    }

    private static string Escape(string name)
    {
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }

    private static EquatableArray<string> Args(params string[] args)
    {
        return new EquatableArray<string>(args);
    }

    private static void Emit(SourceProductionContext spc, TypeModel model)
    {
        foreach (var diagnostic in model.Diagnostics)
        {
            spc.ReportDiagnostic(diagnostic.ToDiagnostic());
        }

        // Emitting a half-built serializer would bury the real error under follow-on ones
        if (model.Diagnostics.Length > 0)
        {
            return;
        }

        var interfaceName = model.IsMessage ? "INetMessage" : "INetSerializable";
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("#nullable enable");
        source.AppendLine("#pragma warning disable CS0612, CS0618 // members may be [Obsolete]");
        if (model.Namespace != null)
        {
            source.AppendLine($"namespace {model.Namespace};");
        }

        source.AppendLine();
        source.AppendLine(
            $"{(model.IsReadOnly ? "readonly " : string.Empty)}partial {model.Keyword} {model.Name} : " +
            $"global::{Ns}.{interfaceName}<{model.Name}>");
        source.AppendLine("{");
        if (model.IsMessage)
        {
            source.AppendLine($"    public static ushort MessageId => {model.MessageId};");
            source.AppendLine(
                "    public static global::FriendShapedMultiplayer.Delivery MessageDelivery => " +
                $"(global::FriendShapedMultiplayer.Delivery){model.Delivery};");
            source.AppendLine(
                $"    public static global::{Ns}.MessageAuthority Authority => " +
                $"(global::{Ns}.MessageAuthority){model.Authority};");
            source.AppendLine();
        }

        source.AppendLine($"    public void Write({WriterType} writer)");
        source.AppendLine("    {");
        source.Append(model.WriteBody);
        source.AppendLine("    }");
        source.AppendLine();
        source.AppendLine($"    public static {model.Name} Read(ref {ReaderType} reader)");
        source.AppendLine("    {");
        source.Append(model.ReadBody);
        source.AppendLine($"        return new {model.Name} {{ {model.Initializers} }};");
        source.AppendLine("    }");
        source.AppendLine("}");

        spc.AddSource($"{model.FullName}.Net.g.cs", SourceText.From(source.ToString(), Encoding.UTF8));
    }

    private static void ReportIdProblems(SourceProductionContext spc, IEnumerable<TypeModel> messages,
        string assemblyName)
    {
        var valid = messages.Where(m => m.MessageId >= 0).ToList();

        if (assemblyName != CoreAssemblyName)
        {
            foreach (var message in valid.Where(m => m.MessageId < FirstGameMessageId))
            {
                spc.ReportDiagnostic(Diagnostic.Create(_reservedId, message.AttributeLocation.ToLocation(),
                    message.MessageId, message.FullName, FirstGameMessageId));
            }
        }

        foreach (var group in valid.GroupBy(m => m.MessageId).Where(g => g.Count() > 1))
        {
            var names = string.Join(", ", group.Select(m => m.FullName).OrderBy(n => n));
            foreach (var message in group)
            {
                spc.ReportDiagnostic(Diagnostic.Create(_duplicateId, message.AttributeLocation.ToLocation(),
                    group.Key, names));
            }
        }
    }

    private sealed class CodeBuilder
    {
        private readonly StringBuilder _builder = new();
        private int _indent;

        public CodeBuilder(int indent)
        {
            _indent = indent;
        }

        public void Line(string line)
        {
            _builder.Append(' ', _indent * 4).AppendLine(line);
        }

        public void Open()
        {
            Line("{");
            _indent++;
        }

        public void Close()
        {
            _indent--;
            Line("}");
        }

        public override string ToString()
        {
            return _builder.ToString();
        }
    }

    // Plain values instead of a Location: a Location holds its syntax tree, which changes on every edit and would
    // defeat the incremental cache. The Location is rebuilt in the sink.
    private sealed record LocationInfo(string FilePath, TextSpan SourceSpan, LinePositionSpan LineSpan)
    {
        public static LocationInfo From(Location location)
        {
            return new LocationInfo(location.SourceTree?.FilePath ?? string.Empty, location.SourceSpan,
                location.GetLineSpan().Span);
        }

        public Location ToLocation()
        {
            return Location.Create(FilePath, SourceSpan, LineSpan);
        }
    }

    private sealed record DiagnosticInfo(string DescriptorId, LocationInfo Location, EquatableArray<string> Args)
    {
        public Diagnostic ToDiagnostic()
        {
            return Diagnostic.Create(_descriptors[DescriptorId], Location.ToLocation(),
                Args.Cast<object>().ToArray());
        }
    }

    private sealed record TypeModel(
        string? Namespace,
        string Name,
        string FullName,
        string Keyword,
        bool IsReadOnly,
        bool IsMessage,
        int MessageId,
        int Delivery,
        int Authority,
        string WriteBody,
        string ReadBody,
        string Initializers,
        EquatableArray<DiagnosticInfo> Diagnostics,
        LocationInfo AttributeLocation)
    {
        public static TypeModel Failed(INamedTypeSymbol type, bool isMessage, int messageId,
            LocationInfo attributeLocation, List<DiagnosticInfo> diagnostics)
        {
            return new TypeModel(null, type.Name, type.ToDisplayString(), "struct", false, isMessage, messageId, 0, 0,
                string.Empty, string.Empty, string.Empty, new EquatableArray<DiagnosticInfo>(diagnostics.ToArray()),
                attributeLocation);
        }
    }
}
