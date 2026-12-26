namespace Adjutant.Core.Models;

/// <summary>Why an account cannot be used. <see cref="Active"/> means it can.</summary>
public enum AccountInactiveReason
{
    Active,

    /// <summary>The owner turned the account off (<see cref="AccountInfo.Enabled"/>).</summary>
    Disabled,

    /// <summary>An instance administrator turned the account off (<see cref="AccountInfo.AdminDisabled"/>).</summary>
    AdminDisabled,

    /// <summary>The provider record is missing, disabled or does not fit (<see cref="AccountInfo.ProviderUnavailable"/>).</summary>
    ProviderUnavailable,

    /// <summary>The provider record changed and the owner has not confirmed it (<see cref="AccountInfo.ProviderUnconfirmed"/>).</summary>
    ProviderChanged,

    /// <summary>An administrator disabled the owner (<see cref="AccountInfo.OwnerDisabled"/>).</summary>
    OwnerDisabled
}

/// <summary>
/// The one rule that decides whether an account can be used by MCP tools: it is enabled, not
/// disabled by an administrator, its provider record is usable and confirmed by the owner, and
/// its owner is enabled.
/// The registry, the tools and the console all use it.
/// </summary>
public static class AccountActivity
{
    /// <summary>
    /// The first reason that makes the account inactive, or <see cref="AccountInactiveReason.Active"/>.
    /// An administrator's decision comes first, so the owner sees that it is not theirs to undo.
    /// </summary>
    public static AccountInactiveReason Check(AccountInfo account) => Check(account, account.OwnerDisabled);

    /// <summary>
    /// <see cref="Check(AccountInfo)"/> with the owner's state given by the caller. The console
    /// and the admin API read accounts from the registry, which does not know the owner's state,
    /// so they pass it here (see <c>IAccountOwnerStatus</c>).
    /// </summary>
    public static AccountInactiveReason Check(AccountInfo account, bool ownerDisabled) =>
        account.AdminDisabled ? AccountInactiveReason.AdminDisabled
        : ownerDisabled ? AccountInactiveReason.OwnerDisabled
        : account.ProviderUnconfirmed ? AccountInactiveReason.ProviderChanged
        : account.ProviderUnavailable ? AccountInactiveReason.ProviderUnavailable
        : !account.Enabled ? AccountInactiveReason.Disabled
        : AccountInactiveReason.Active;

    public static bool IsActive(AccountInfo account) => Check(account) == AccountInactiveReason.Active;

    /// <summary>A short name for the reason, as tools and the admin API report it.</summary>
    public static string Describe(AccountInactiveReason reason) => reason switch
    {
        AccountInactiveReason.Active => "active",
        AccountInactiveReason.Disabled => "disabled",
        AccountInactiveReason.AdminDisabled => "disabledByAdministrator",
        AccountInactiveReason.ProviderUnavailable => "providerUnavailable",
        AccountInactiveReason.ProviderChanged => "providerChanged",
        AccountInactiveReason.OwnerDisabled => "ownerDisabled",
        _ => "inactive"
    };
}
