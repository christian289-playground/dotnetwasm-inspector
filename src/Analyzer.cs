using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>JS 진입점. 모든 호출은 JSON을 돌려주며, 잘못된 입력은 <c>{ "error": "…" }</c>가 됩니다.</summary>
public static partial class Analyzer
{
    static AssemblyModel? current;

    [JSExport]
    public static string Load([JSMarshalAs<JSType.Array<JSType.Number>>] byte[] image)
    {
        current?.Dispose();
        current = null;
        try
        {
            current = AssemblyModel.Open(image);
            return JsonSerializer.Serialize(current.Report, ReportJson.Default.AssemblyReport);
        }
        catch (Exception error) when (AssemblyModel.IsMalformed(error))
        {
            return Failed(error);
        }
    }

    [JSExport]
    public static string Search(string query, bool includeGenerated) =>
        JsonSerializer.Serialize(current!.Search(query, includeGenerated), ReportJson.Default.SearchResult);

    [JSExport]
    public static string Describe(int typeId, string methodQuery, bool includeGenerated)
    {
        try
        {
            return JsonSerializer.Serialize(current!.Describe(typeId, methodQuery, includeGenerated), ReportJson.Default.TypeDetail);
        }
        catch (Exception error) when (AssemblyModel.IsMalformed(error))
        {
            return Failed(error);
        }
    }

    // InvalidDataException만 직접 작성한 안내문을 담고 있고, 나머지는 파서의 내부 오류입니다.
    static string Failed(Exception error) => JsonSerializer.Serialize(
        new Failure(error is InvalidDataException ? error.Message : "손상되었거나 지원하지 않는 .NET 메타데이터입니다."),
        ReportJson.Default.Failure);
}

sealed record Fact(string Label, string Value);
sealed record ReferenceEntry(string Name, string Version, string Token);
sealed record AssemblyReport(string Name, List<Fact> Facts, List<ReferenceEntry> References, int ReferenceCount,
    int TypeCount, int MethodCount, bool ForwardersOnly);
sealed record TypeRow(int Id, string Name, string Kind);
sealed record TypeGroup(string Namespace, List<TypeRow> Types);
sealed record SearchResult(List<TypeGroup> Groups, int Matched, int Shown);
sealed record MethodEntry(string Name, string Signature, List<string> Attributes, string Details);
sealed record TypeDetail(string Name, string Namespace, string Declaration, string Summary, List<string> Attributes, List<MethodEntry> Methods, int Matched);
sealed record Failure(string Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AssemblyReport))]
[JsonSerializable(typeof(SearchResult))]
[JsonSerializable(typeof(TypeDetail))]
[JsonSerializable(typeof(Failure))]
sealed partial class ReportJson : JsonSerializerContext;
