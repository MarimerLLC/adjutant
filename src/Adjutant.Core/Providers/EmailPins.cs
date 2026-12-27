namespace Adjutant.Core.Providers;

/// <summary>
/// The refusal shared by the providers that have no pinned emails, or whose pins aren't supported yet.
/// </summary>
internal static class EmailPins
{
    public const string UnsupportedMessage =
        "Pinned emails are supported only on Microsoft 365 and Outlook.com accounts.";

    public static NotSupportedException Unsupported() => new(UnsupportedMessage);
}
