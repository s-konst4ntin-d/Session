using System.Text.RegularExpressions;

namespace Session.Client.Core.Protocol;

/// <summary>Формат идентификаторов (shared/protocol.md §3): префикс + ASCII <c>A–Z a–z 0–9 . _ : -</c>, всего 1–128 символов.</summary>
public static partial class ProtocolIds
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$")]
    private static partial Regex Generic();

    [GeneratedRegex(@"^s_[A-Za-z0-9][A-Za-z0-9._:-]{0,125}$")]
    private static partial Regex Session();

    [GeneratedRegex(@"^u_[A-Za-z0-9][A-Za-z0-9._:-]{0,125}$")]
    private static partial Regex Utterance();

    [GeneratedRegex(@"^r_[A-Za-z0-9][A-Za-z0-9._:-]{0,125}$")]
    private static partial Regex Request();

    public static bool IsValidSessionId(string? value) => value is not null && Session().IsMatch(value);

    public static bool IsValidUtteranceId(string? value) => value is not null && Utterance().IsMatch(value);

    public static bool IsValidRequestId(string? value) => value is not null && Request().IsMatch(value);

    public static bool IsValidIdentifier(string? value) => value is not null && Generic().IsMatch(value);

    /// <summary>Идентификатор запроса ответа, создаваемый клиентом: <c>r_00000001</c>.</summary>
    public static string NewRequestId(long counter) => $"r_{counter:D8}";

    public static string NewPingId(long counter) => $"p_{counter:D8}";
}
