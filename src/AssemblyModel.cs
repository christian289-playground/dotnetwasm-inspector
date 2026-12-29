using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>열어 둔 파일 하나. 바이트로만 읽으며 어셈블리로 로드하거나 실행하지 않습니다.</summary>
sealed class AssemblyModel : IDisposable
{
    const int MaxBytes = 64 * 1024 * 1024;
    const int MaxTypes = 50_000;
    const int MaxShownTypes = 500;
    const int MaxScannedMethods = 20_000;
    const int MaxShownMethods = 300;
    const int MaxReferences = 500;
    const int MaxSignatureText = 2_000;

    static readonly Dictionary<string, string> AssemblyFacts = new()
    {
        ["TargetFramework"] = "대상 프레임워크",
        ["AssemblyFileVersion"] = "파일 버전",
        ["AssemblyInformationalVersion"] = "제품 버전",
        ["AssemblyProduct"] = "제품",
        ["AssemblyCompany"] = "회사",
        ["AssemblyDescription"] = "설명",
        ["AssemblyConfiguration"] = "빌드 구성",
    };

    sealed record IndexedType(int Id, string Namespace, string Name, string FullName, string Kind, bool Generated);

    readonly PEReader pe;
    readonly MetadataReader reader;
    readonly MetadataNames names;
    readonly List<IndexedType> types = [];

    public AssemblyReport Report { get; }

    public static bool IsMalformed(Exception error) => error is InvalidDataException or BadImageFormatException
        or ArgumentException or InvalidOperationException or InvalidCastException or OverflowException
        or IndexOutOfRangeException or OutOfMemoryException or System.Security.SecurityException; // 마지막은 잘못된 공개 키

    public static AssemblyModel Open(byte[] image)
    {
        if (image.Length > MaxBytes) throw new InvalidDataException("파일이 64 MB를 넘어 분석하지 않습니다.");
        if (image is not [(byte)'M', (byte)'Z', ..]) throw new InvalidDataException("PE 파일이 아닙니다. .NET DLL 또는 EXE를 선택해 주세요.");

        var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
        try
        {
            if (!pe.HasMetadata)
                throw new InvalidDataException(".NET 메타데이터가 없는 네이티브 파일입니다. .NET 앱의 실행용 exe라면 같은 이름의 dll을 선택해 주세요.");
            return new AssemblyModel(pe);
        }
        catch
        {
            pe.Dispose();
            throw;
        }
    }

    AssemblyModel(PEReader pe)
    {
        this.pe = pe;
        reader = pe.GetMetadataReader();
        names = new MetadataNames(reader);
        foreach (var handle in reader.TypeDefinitions)
        {
            // TypeDef 첫 행은 컴파일러 생성 형식이 아니라 모듈 자체를 나타냅니다.
            if (MetadataTokens.GetRowNumber(handle) == 1) continue;
            if (types.Count == MaxTypes) break;
            types.Add(Index(handle));
        }
        types.Sort(static (a, b) => string.CompareOrdinal(a.Namespace, b.Namespace) is var order and not 0
            ? order
            : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        Report = BuildReport();
    }

    public void Dispose() => pe.Dispose();

    public SearchResult Search(string query, bool includeGenerated)
    {
        query = query.Trim();
        var groups = new List<TypeGroup>();
        var matched = 0;
        var shown = 0;
        foreach (var type in types)
        {
            if (!includeGenerated && type.Generated) continue;
            if (!type.FullName.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            matched++;
            if (shown == MaxShownTypes) continue;
            if (groups.Count == 0 || groups[^1].Namespace != type.Namespace) groups.Add(new(type.Namespace, []));
            groups[^1].Types.Add(new(type.Id, type.Name, type.Kind));
            shown++;
        }
        return new(groups, matched, shown);
    }

    public TypeDetail Describe(int typeId, string methodQuery, bool includeGenerated)
    {
        names.ResetBudget();
        methodQuery = methodQuery.Trim();

        var handle = MetadataTokens.TypeDefinitionHandle(typeId);
        var type = reader.GetTypeDefinition(handle);
        var (space, rawName) = names.DefinitionName(handle);
        var typeParameters = names.Parameters(type.GetGenericParameters());
        var name = MetadataNames.Instantiate(rawName, typeParameters);
        var kind = Kind(type);

        var constructorName = rawName[(rawName.LastIndexOf('.') + 1)..];
        if (constructorName.IndexOf('`') is >= 0 and var tick) constructorName = constructorName[..tick];

        var methods = new List<MethodEntry>();
        var matched = 0;
        var scanned = 0;
        var declared = type.GetMethods();
        foreach (var methodHandle in declared)
        {
            if (++scanned > MaxScannedMethods) break;
            var method = reader.GetMethodDefinition(methodHandle);
            var methodName = names.Text(method.Name);
            // 컴파일러가 만든 이름만 '<'로 시작합니다(명시적 인터페이스 구현은 중간에만 '<'가 있음).
            if (!includeGenerated && methodName.StartsWith('<')) continue;
            if (!methodName.Contains(methodQuery, StringComparison.OrdinalIgnoreCase)) continue;
            matched++;
            if (methods.Count < MaxShownMethods)
                methods.Add(DescribeMethod(methodHandle, method, methodName, constructorName, kind == "interface", typeParameters));
        }

        var summary = $"필드 {type.GetFields().Count:N0} · 속성 {type.GetProperties().Count:N0} · 이벤트 {type.GetEvents().Count:N0} · "
            + $"메서드 {declared.Count:N0} · 토큰 0x{MetadataTokens.GetToken(handle):X8}";
        return new(name, space, Declaration(type, kind, name, new(typeParameters, [])), summary,
            names.Attributes(type.GetCustomAttributes()), methods, matched);
    }

    IndexedType Index(TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var (space, rawName) = names.DefinitionName(handle);
        var generated = rawName.StartsWith('<') || rawName.Contains(".<")
            || names.Attributes(type.GetCustomAttributes()).Contains("CompilerGenerated");
        var name = MetadataNames.Instantiate(rawName, names.Parameters(type.GetGenericParameters()));
        var fullName = space.Length == 0 ? name : $"{space}.{name}";
        return new(MetadataTokens.GetRowNumber(handle), space, name, fullName, Kind(type), generated);
    }

    string Kind(TypeDefinition type)
    {
        if ((type.Attributes & TypeAttributes.Interface) != 0) return "interface";
        return SystemBaseName(type) switch
        {
            "Enum" => "enum",
            // System.Enum 자체는 ValueType을 상속하지만 클래스입니다.
            "ValueType" when !reader.StringComparer.Equals(type.Name, "Enum") => "struct",
            "MulticastDelegate" => "delegate",
            _ => "class",
        };
    }

    // 기본 형식이 System 네임스페이스에 있으면 그 이름.
    string? SystemBaseName(TypeDefinition type)
    {
        var handle = type.BaseType;
        if (handle.IsNil) return null;
        StringHandle space, name;
        switch (handle.Kind)
        {
            case HandleKind.TypeReference:
                var reference = reader.GetTypeReference((TypeReferenceHandle)handle);
                (space, name) = (reference.Namespace, reference.Name);
                break;
            case HandleKind.TypeDefinition:
                var definition = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                (space, name) = (definition.Namespace, definition.Name);
                break;
            default:
                return null;
        }
        return reader.StringComparer.Equals(space, "System") ? names.Text(name) : null;
    }

    string Declaration(TypeDefinition type, string kind, string name, GenericContext context)
    {
        var flags = type.Attributes;
        var text = new StringBuilder((flags & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.Public or TypeAttributes.NestedPublic => "public ",
            TypeAttributes.NestedPrivate => "private ",
            TypeAttributes.NestedFamily => "protected ",
            TypeAttributes.NestedFamORAssem => "protected internal ",
            TypeAttributes.NestedFamANDAssem => "private protected ",
            _ => "internal ",
        });

        var bases = new List<string>();
        if (kind == "class")
        {
            var isAbstract = (flags & TypeAttributes.Abstract) != 0;
            var isSealed = (flags & TypeAttributes.Sealed) != 0;
            text.Append(isAbstract && isSealed ? "static " : isAbstract ? "abstract " : isSealed ? "sealed " : "");
            if (SystemBaseName(type) != "Object" && names.TypeName(type.BaseType, context) is { } baseName) bases.Add(baseName);
        }
        foreach (var handle in type.GetInterfaceImplementations())
        {
            if (bases.Count == 16) break;
            if (names.TypeName(reader.GetInterfaceImplementation(handle).Interface, context) is { } implemented) bases.Add(implemented);
        }

        text.Append(kind).Append(' ').Append(name);
        if (bases.Count > 0) text.Append(" : ").AppendJoin(", ", bases);
        return MetadataNames.Clip(text.ToString(), MaxSignatureText);
    }

    MethodEntry DescribeMethod(MethodDefinitionHandle handle, MethodDefinition method, string name, string constructorName,
        bool inInterface, ImmutableArray<string> typeParameters)
    {
        var attributes = names.Attributes(method.GetCustomAttributes());
        string signature, body;
        try
        {
            signature = Signature(method, name, constructorName, inInterface, typeParameters, attributes.Contains("AsyncStateMachine"));
        }
        catch (Exception error) when (IsMalformed(error))
        {
            signature = $"{name}(…) — 서명을 해석할 수 없습니다";
        }
        try
        {
            body = Body(method);
        }
        catch (Exception error) when (IsMalformed(error))
        {
            body = "IL 본문을 읽을 수 없습니다";
        }
        return new(name, signature, attributes, $"{body} · 토큰 0x{MetadataTokens.GetToken(handle):X8}");
    }

    string Signature(MethodDefinition method, string name, string constructorName, bool inInterface,
        ImmutableArray<string> typeParameters, bool isAsync)
    {
        if (names.TooLong(method.Signature)) return $"{name}(…) — 서명이 너무 길어 표시하지 않습니다";
        var methodParameters = names.Parameters(method.GetGenericParameters());
        var signature = method.DecodeSignature(names, new(typeParameters, methodParameters));

        var parameters = new Parameter?[signature.ParameterTypes.Length];
        var rows = 0;
        foreach (var handle in method.GetParameters())
        {
            // 정상 파일의 행 수는 매개변수 수 + 반환값 1개를 넘지 않습니다.
            if (++rows > parameters.Length + 1) break;
            var parameter = reader.GetParameter(handle);
            if (parameter.SequenceNumber > 0 && parameter.SequenceNumber <= parameters.Length)
                parameters[parameter.SequenceNumber - 1] = parameter;
        }

        var flags = method.Attributes;
        var text = new StringBuilder();
        if (name != ".cctor")
        {
            text.Append((flags & MethodAttributes.MemberAccessMask) switch
            {
                MethodAttributes.Public => "public ",
                MethodAttributes.Family => "protected ",
                MethodAttributes.Assembly => "internal ",
                MethodAttributes.FamORAssem => "protected internal ",
                MethodAttributes.FamANDAssem => "private protected ",
                _ => "private ",
            });
        }
        if ((flags & MethodAttributes.Static) != 0) text.Append("static ");
        if ((flags & MethodAttributes.PinvokeImpl) != 0) text.Append("extern ");
        if (!inInterface) text.Append(VirtualModifier(flags));
        if (isAsync) text.Append("async ");

        var isConstructor = name is ".ctor" or ".cctor";
        if (!isConstructor) text.Append(signature.ReturnType).Append(' ');
        text.Append(isConstructor ? constructorName : name);
        if (!methodParameters.IsEmpty) text.Append('<').AppendJoin(", ", methodParameters).Append('>');
        text.Append('(');
        for (var i = 0; i < parameters.Length && text.Length <= MaxSignatureText; i++)
        {
            if (i > 0) text.Append(", ");
            var type = signature.ParameterTypes[i];
            var parameterName = "";
            if (parameters[i] is { } parameter)
            {
                parameterName = names.Text(parameter.Name);
                var direction = parameter.Attributes & (ParameterAttributes.In | ParameterAttributes.Out);
                if (direction is ParameterAttributes.In or ParameterAttributes.Out && type.StartsWith("ref ", StringComparison.Ordinal))
                    type = (direction == ParameterAttributes.Out ? "out " : "in ") + type[4..];
            }
            text.Append(type).Append(' ');
            if (parameterName.Length > 0) text.Append(parameterName);
            else text.Append("arg").Append(i + 1);
        }
        text.Append(')');
        return MetadataNames.Clip(text.ToString(), MaxSignatureText);
    }

    static string VirtualModifier(MethodAttributes flags)
    {
        if ((flags & MethodAttributes.Virtual) == 0) return "";
        var overrides = (flags & MethodAttributes.NewSlot) == 0;
        if ((flags & MethodAttributes.Abstract) != 0) return overrides ? "abstract override " : "abstract ";
        var isFinal = (flags & MethodAttributes.Final) != 0;
        if (overrides) return isFinal ? "sealed override " : "override ";
        return isFinal ? "" : "virtual ";
    }

    string Body(MethodDefinition method)
    {
        var address = method.RelativeVirtualAddress;
        if (address == 0 || (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) return "IL 본문 없음";
        var body = pe.GetMethodBody(address);
        var text = $"IL {body.GetILReader().Length:N0}바이트 · 최대 스택 {body.MaxStack}";
        return body.ExceptionRegions.IsEmpty ? text : $"{text} · 예외 처리 {body.ExceptionRegions.Length}개";
    }

    AssemblyReport BuildReport()
    {
        var module = reader.GetModuleDefinition();
        var moduleName = names.Text(module.Name);
        var name = moduleName;
        var facts = new List<Fact>();
        if (reader.IsAssembly)
        {
            var assembly = reader.GetAssemblyDefinition();
            name = names.Text(assembly.Name);
            var culture = names.Text(assembly.Culture);
            facts.Add(new("버전", assembly.Version.ToString()));
            facts.Add(new("문화권", culture.Length == 0 ? "neutral" : culture));
            facts.Add(new("공개 키 토큰", KeyToken(reader.GetBlobBytes(assembly.PublicKey), isFullKey: true)));
            AddAttributeFacts(facts, assembly.GetCustomAttributes());
        }
        else
        {
            facts.Add(new("어셈블리 매니페스트", "없음 (netmodule)"));
        }
        facts.Add(new("모듈", moduleName));
        // OutputType이 Exe인 .NET 어셈블리는 파일 이름이 .dll이어도 실행 형식입니다.
        facts.Add(new("출력 형식", pe.PEHeaders.IsDll ? "라이브러리" : "실행 어셈블리"));
        facts.Add(new("아키텍처", Architecture()));
        facts.Add(new("메타데이터 버전", MetadataNames.Clip(reader.MetadataVersion)));
        facts.Add(new("MVID", reader.GetGuid(module.Mvid).ToString()));

        var references = new List<ReferenceEntry>();
        foreach (var handle in reader.AssemblyReferences)
        {
            if (references.Count == MaxReferences) break;
            var reference = reader.GetAssemblyReference(handle);
            var token = KeyToken(reader.GetBlobBytes(reference.PublicKeyOrToken), (reference.Flags & AssemblyFlags.PublicKey) != 0);
            references.Add(new(names.Text(reference.Name), reference.Version.ToString(), token));
        }
        references.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));

        var typeCount = Math.Max(0, reader.TypeDefinitions.Count - 1);
        if (typeCount > types.Count) facts.Add(new("형식 검색 범위", $"처음 {types.Count:N0}개"));
        var forwardersOnly = typeCount == 0 && reader.ExportedTypes.Any(handle => reader.GetExportedType(handle).IsForwarder);
        return new(name, facts, references, reader.AssemblyReferences.Count, typeCount, reader.MethodDefinitions.Count, forwardersOnly);
    }

    void AddAttributeFacts(List<Fact> facts, CustomAttributeHandleCollection handles)
    {
        foreach (var handle in handles.Take(256))
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (names.AttributeName(attribute) is not { } type || !AssemblyFacts.TryGetValue(type, out var label)) continue;
            // 문자열 인수 하나짜리 특성: prolog 0x0001 뒤에 직렬화된 문자열.
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.Length > 2 && blob.ReadUInt16() == 1 && blob.ReadSerializedString() is { Length: > 0 } value)
                facts.Add(new(label, MetadataNames.Clip(value)));
        }
    }

    string Architecture()
    {
        var machine = pe.PEHeaders.CoffHeader.Machine;
        var flags = pe.PEHeaders.CorHeader?.Flags ?? 0;
        return machine switch
        {
            Machine.I386 when (flags & CorFlags.Prefers32Bit) != 0 => "AnyCPU (32비트 선호)",
            Machine.I386 when (flags & CorFlags.Requires32Bit) != 0 => "x86",
            Machine.I386 when (flags & CorFlags.ILOnly) != 0 => "AnyCPU",
            Machine.I386 => "x86",
            Machine.Amd64 => "x64",
            Machine.Arm64 => "ARM64",
            _ => machine.ToString(),
        };
    }

    static string KeyToken(byte[] keyOrToken, bool isFullKey)
    {
        if (keyOrToken.Length == 0) return "없음";
        if (isFullKey)
        {
            var assemblyName = new AssemblyName();
            assemblyName.SetPublicKey(keyOrToken);
            keyOrToken = assemblyName.GetPublicKeyToken()!;
        }
        return Convert.ToHexStringLower(keyOrToken.AsSpan(0, Math.Min(keyOrToken.Length, 8)));
    }
}
