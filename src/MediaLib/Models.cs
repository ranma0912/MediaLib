using System.Text.Json;

namespace MediaLib.Models;

public sealed class AppException : Exception
{
    public string ErrorClass { get; }
    public int Status { get; }
    public bool Retryable { get; }
    public AppException(string errorClass, string message, int status = 422, bool retryable = false) : base(message)
    { ErrorClass = errorClass; Status = status; Retryable = retryable; }
}

public static class Api
{
    public static object Ok(object data, HttpContext ctx) => new
    {
        data,
        traceId = ctx.TraceIdentifier,
        serverTimeUtc = DateTime.UtcNow.ToString("o")
    };

    public static IResult Error(string errorClass, string message, int status, bool retryable, HttpContext ctx) =>
        Results.Json(new { errorClass, message, traceId = ctx.TraceIdentifier, retryable }, statusCode: status);

    public static string J(object value) => JsonSerializer.Serialize(value);
}

public sealed record ParseResult(
    List<string> Candidates,
    string Type,
    int? Season,
    double? Episode,
    int? Year,
    List<string> TechTags,
    double Confidence,
    bool NeedConfirm,
    string MatchedRule = null);

/// <summary>
/// 候选对照页展示用：实际用于检索的名称与命中规则明细。
/// 自动解析时展示文件名经规则处理后的结果；人工输入（FromOverride=true）时展示输入值本身，
/// 因为输入是检索旁路，不经过任何文件名规则，也不做修饰。
/// </summary>
public sealed record ParseTrace(
    string OriginalName,
    string Preprocessed,
    List<string> MatchedIgnoreRules,
    string MatchedParseRule,
    List<string> SearchTitles,
    bool FromOverride = false);

public sealed record CandidateRecord(
    string Source,
    string ExternalId,
    string Title,
    string OriginalTitle,
    string Overview,
    int? Year,
    int? EpisodeCount,
    int? SeasonCount,
    List<EpisodeRecord> Episodes,
    List<PersonRecord> Cast,
    double Confidence,
    string Payload,
    string ReleaseDate = null,
    string PosterUrl = null,
    string Region = null,
    string Genre = null);

public sealed record EpisodeRecord(int? Season, double? Episode, string Title, string Overview, string ExternalId);
public sealed record PersonRecord(string Name, string Character, string ExternalId);

public sealed record TaskEnvelope(string Id, string Type, Func<ITaskContext, CancellationToken, Task> Work, string Operator, string Payload);

public interface ITaskContext
{
    string TaskId { get; }
    void Report(int percent, string stage, int processed = 0, int total = 0);
}

public sealed record ProgressMessage(string TaskId, string Type, int Percent, string Stage, int Processed, int Total, string State);

/// <summary>自动整理编排的结果：物理落盘成功与按 Skip 策略视为已整理的记录均计入 OrganizedFiles。</summary>
public sealed class AutoOrganizeReport
{
    public int Organized { get; set; }
    /// <summary>其中因目标已存在、按 Skip 冲突策略未物理落盘但视为已整理的数量（Organized 的子集）。</summary>
    public int SkippedAsOrganized { get; set; }
    public int OrganizeFailed { get; set; }
    public int PlanConflicts { get; set; }
    public List<object> OrganizedFiles { get; set; } = new();
}

public sealed record WatchRawEvent(string Root, string Path, string OldPath, string Type, DateTime At);
