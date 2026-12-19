namespace Harness.Core;

/// <summary>
/// Expected, user-explainable refusal from Core (validation, ACL, busy tree, conflict).
/// Code is stable for the UI; Message is a readable Russian explanation without secrets.
/// </summary>
public sealed class HarnessException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    public static HarnessException NotFound(string what) => new("NotFound", $"{what}: не найдено.");
    public static HarnessException Denied(string why) => new("AccessDenied", why);
    public static HarnessException Invalid(string why) => new("Validation", why);
    public static HarnessException Busy(string why) => new("Busy", why);
    public static HarnessException Conflict(string why) => new("Conflict", why);
}
