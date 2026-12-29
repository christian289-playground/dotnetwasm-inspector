using System.Collections.Immutable;
using System.Reflection.Metadata;

readonly record struct GenericContext(ImmutableArray<string> Type, ImmutableArray<string> Method);

/// <summary>
/// 메타데이터 핸들을 화면 표시용 C# 이름으로 바꿉니다. 입력 파일은 신뢰할 수 없으므로
/// 이름과 조합 결과를 자르고, 중첩·재귀 깊이를 제한하며, 한 작업이 디코딩하는 글자 수에도 상한을 둡니다.
/// </summary>
sealed class MetadataNames(MetadataReader reader) : ISignatureTypeProvider<string, GenericContext>
{
    const int MaxName = 300;
    const int MaxComposed = 1_000;
    const int MaxSignatureBytes = 1_024;
    const int MaxNesting = 16;
    const int MaxSpecificationDepth = 4;
    const int MaxGenericParameters = 32;
    const int MaxAttributes = 16;
    const int TextBudget = 16_000_000;

    int budget = TextBudget;
    int specificationDepth;

    public void ResetBudget() => budget = TextBudget;

    public static string Clip(string text, int max = MaxComposed) =>
        text.Length <= max ? text : string.Concat(text.AsSpan(0, max), "…");

    public string Text(StringHandle handle)
    {
        var text = reader.GetString(handle);
        budget -= text.Length;
        if (budget < 0) throw new InvalidDataException("메타데이터의 이름이 비정상적으로 커서 분석을 중단했습니다.");
        return Clip(text, MaxName);
    }

    // 서명 디코더는 재귀적이므로 비정상적으로 긴 blob은 디코딩하지 않습니다.
    public bool TooLong(BlobHandle signature) => reader.GetBlobReader(signature).Length > MaxSignatureBytes;

    /// <summary>`가 붙은 원본 이름("Outer`1.Inner")과 가장 바깥 형식의 네임스페이스.</summary>
    public (string Namespace, string Name) DefinitionName(TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = Text(type.Name);
        for (var depth = 0; depth < MaxNesting && type.GetDeclaringType() is { IsNil: false } parent; depth++)
        {
            type = reader.GetTypeDefinition(parent);
            name = Clip($"{Text(type.Name)}.{name}");
        }
        return (Text(type.Namespace), name);
    }

    string ReferenceName(TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var name = Text(type.Name);
        for (var depth = 0; depth < MaxNesting && type.ResolutionScope.Kind == HandleKind.TypeReference; depth++)
        {
            type = reader.GetTypeReference((TypeReferenceHandle)type.ResolutionScope);
            name = Clip($"{Text(type.Name)}.{name}");
        }
        return name;
    }

    /// <summary>기본 형식이나 인터페이스처럼 TypeDef/Ref/Spec 어느 것이든 될 수 있는 핸들의 이름.</summary>
    public string? TypeName(EntityHandle handle, GenericContext context) => handle.Kind switch
    {
        _ when handle.IsNil => null,
        HandleKind.TypeDefinition => DefinitionName((TypeDefinitionHandle)handle).Name,
        HandleKind.TypeReference => ReferenceName((TypeReferenceHandle)handle),
        HandleKind.TypeSpecification => GetTypeFromSpecification(reader, context, (TypeSpecificationHandle)handle, 0),
        _ => null,
    };

    public ImmutableArray<string> Parameters(GenericParameterHandleCollection handles)
    {
        if (handles.Count == 0) return [];
        var names = ImmutableArray.CreateBuilder<string>(Math.Min(handles.Count, MaxGenericParameters));
        foreach (var handle in handles)
        {
            if (names.Count == MaxGenericParameters) break;
            names.Add(Text(reader.GetGenericParameter(handle).Name));
        }
        return names.ToImmutable();
    }

    /// <summary>`개수 접미사를 따라 형식 인수를 배분합니다: "Dictionary`2.Enumerator" → "Dictionary&lt;K, V&gt;.Enumerator".</summary>
    public static string Instantiate(string name, ImmutableArray<string> arguments)
    {
        if (!name.Contains('`') && arguments.IsEmpty) return name;
        var parts = name.Split('.');
        var used = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var tick = parts[i].LastIndexOf('`');
            if (tick < 0 || !int.TryParse(parts[i].AsSpan(tick + 1), out var arity)) continue;
            var take = Math.Clamp(arity, 0, arguments.Length - used);
            parts[i] = parts[i][..tick];
            if (take > 0) parts[i] += $"<{string.Join(", ", arguments.AsSpan(used, take))}>";
            used += take;
        }
        var result = string.Join('.', parts);
        if (used < arguments.Length) result += $"<{string.Join(", ", arguments.AsSpan(used, arguments.Length - used))}>";
        return Clip(result);
    }

    /// <summary>특성 형식 이름에서 네임스페이스와 "Attribute" 접미사를 뺀 것.</summary>
    public string? AttributeName(CustomAttribute attribute)
    {
        var owner = attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
            _ => default(EntityHandle),
        };
        if (TypeName(owner, new([], [])) is not { } name) return null;
        // 제네릭 특성은 "FooAttribute<int>" 형태이므로 형식 인수 앞의 접미사를 제거합니다.
        var end = name.IndexOf('<') is > 0 and var arguments ? arguments : name.Length;
        return name.AsSpan(0, end).EndsWith("Attribute") ? name.Remove(end - "Attribute".Length, "Attribute".Length) : name;
    }

    public List<string> Attributes(CustomAttributeHandleCollection handles)
    {
        var names = new List<string>();
        foreach (var handle in handles)
        {
            if (names.Count == MaxAttributes) break;
            if (AttributeName(reader.GetCustomAttribute(handle)) is { } name) names.Add(name);
        }
        return names;
    }

    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode switch
    {
        PrimitiveTypeCode.Void => "void",
        PrimitiveTypeCode.Boolean => "bool",
        PrimitiveTypeCode.Char => "char",
        PrimitiveTypeCode.SByte => "sbyte",
        PrimitiveTypeCode.Byte => "byte",
        PrimitiveTypeCode.Int16 => "short",
        PrimitiveTypeCode.UInt16 => "ushort",
        PrimitiveTypeCode.Int32 => "int",
        PrimitiveTypeCode.UInt32 => "uint",
        PrimitiveTypeCode.Int64 => "long",
        PrimitiveTypeCode.UInt64 => "ulong",
        PrimitiveTypeCode.Single => "float",
        PrimitiveTypeCode.Double => "double",
        PrimitiveTypeCode.String => "string",
        PrimitiveTypeCode.IntPtr => "nint",
        PrimitiveTypeCode.UIntPtr => "nuint",
        PrimitiveTypeCode.Object => "object",
        _ => typeCode.ToString(),
    };

    public string GetTypeFromDefinition(MetadataReader _, TypeDefinitionHandle handle, byte rawTypeKind) => DefinitionName(handle).Name;

    public string GetTypeFromReference(MetadataReader _, TypeReferenceHandle handle, byte rawTypeKind) => ReferenceName(handle);

    public string GetTypeFromSpecification(MetadataReader _, GenericContext context, TypeSpecificationHandle handle, byte rawTypeKind)
    {
        var specification = reader.GetTypeSpecification(handle);
        // TypeSpec은 자기 자신을 가리킬 수 있습니다.
        if (specificationDepth == MaxSpecificationDepth || TooLong(specification.Signature)) return "…";
        specificationDepth++;
        try { return specification.DecodeSignature(this, context); }
        finally { specificationDepth--; }
    }

    public string GetSZArrayType(string elementType) => Clip(elementType + "[]");

    public string GetArrayType(string elementType, ArrayShape shape) =>
        Clip($"{elementType}[{new string(',', Math.Clamp(shape.Rank, 1, 32) - 1)}]");

    public string GetByReferenceType(string elementType) => Clip("ref " + elementType);

    public string GetPointerType(string elementType) => Clip(elementType + "*");

    public string GetPinnedType(string elementType) => elementType;

    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;

    public string GetFunctionPointerType(MethodSignature<string> signature) =>
        Clip($"delegate*<{string.Join(", ", signature.ParameterTypes.Append(signature.ReturnType))}>");

    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => Instantiate(genericType, typeArguments);

    public string GetGenericTypeParameter(GenericContext context, int index) => index < context.Type.Length ? context.Type[index] : $"T{index}";

    public string GetGenericMethodParameter(GenericContext context, int index) => index < context.Method.Length ? context.Method[index] : $"M{index}";
}
