using System.Text.Json;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Spectre.Console;

namespace Adjutant.Cli.Commands;

internal static class AccountConfigurationEntry
{
    /// <summary>
    /// Reads an account entry. Hand-edited numbers and booleans are read as text, so one account's
    /// settings never make a command about another account fail.
    /// </summary>
    public static AccountInfo Read(Dictionary<string, JsonElement> account) => AccountConfigJson.ReadAccount(account);

    /// <summary>
    /// Reads an account entry and merges its provider record (<c>ProviderId</c>) from the
    /// <c>Providers</c> array of the same <c>Adjutant</c> section, as the server does. The record's
    /// client secret is decrypted with <paramref name="protector"/>. When the record cannot be
    /// used, the result is not usable and its config is empty: the command must stop.
    /// </summary>
    public static EffectiveAccount Resolve(
        Dictionary<string, JsonElement> account, JsonElement adjutantSection, PasswordProtector? protector) =>
        AccountConfigJson.ResolveAccount(
            Read(account), AccountConfigJson.ReadProviders(adjutantSection), protector is null ? null : protector.Unprotect);

    /// <summary>
    /// Writes an error and returns true when the provider record of the account cannot be used.
    /// </summary>
    public static bool ReportIfUnusable(EffectiveAccount effective)
    {
        if (AccountConfigJson.DescribeProviderProblem(effective) is not { } problem)
            return false;

        AnsiConsole.MarkupLine(
            $"[red]Error: Account '{Markup.Escape(effective.Account.Id)}' cannot be used: {Markup.Escape(problem)}.[/]");
        AnsiConsole.MarkupLine(effective.Status == ProviderLinkStatus.Unconfirmed
            ? "[dim]The owner must review and confirm the change on the My accounts page of the admin console.[/]"
            : "[dim]Fix the provider record in the admin console (Providers page), or link the account to another record.[/]");
        return true;
    }

    /// <summary>
    /// Adds the account, or replaces the entry with the same ID. A replaced entry keeps its
    /// owner and an administrator's disable. It keeps its provider record only when the record
    /// does not override or refuse the new settings; else the link is dropped with a warning,
    /// and the account uses the new settings.
    /// </summary>
    /// <param name="adjutantSection">The <c>Adjutant</c> section, to read the provider records.</param>
    /// <param name="unprotectSecret">Decrypts a record's client secret, to compare it with a new one.</param>
    public static void AddOrReplace(
        List<Dictionary<string, object>> accounts, string accountId, Dictionary<string, object> account,
        Dictionary<string, object>? adjutantSection = null, Func<string, string>? unprotectSecret = null)
    {
        var index = accounts.FindIndex(a =>
            (a.TryGetValue("Id", out var id) || a.TryGetValue("id", out id)) &&
            string.Equals(id?.ToString(), accountId, StringComparison.OrdinalIgnoreCase));

        if (index < 0)
        {
            AnsiConsole.MarkupLine($"[green]Adding new account '{accountId}'...[/]");
            accounts.Add(account);
            return;
        }

        var previous = accounts[index];
        var existingId = (previous.TryGetValue("Id", out var id) ? id : previous["id"]).ToString();
        if (!string.Equals(existingId, accountId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Use the existing account ID '{existingId}' exactly as written.");

        // The new entry would otherwise drop the owner and an administrator's disable.
        foreach (var property in AccountConfigJson.KeptOnReplace)
        {
            if (previous.TryGetValue(property, out var value))
                account[property] = value;
        }

        KeepProviderLinkIfUnchanged(previous, account, adjutantSection, unprotectSecret);

        AnsiConsole.MarkupLine($"[yellow]Account '{accountId}' already exists. Updating...[/]");
        accounts[index] = account;
    }

    private static void KeepProviderLinkIfUnchanged(
        Dictionary<string, object> previous, Dictionary<string, object> account,
        Dictionary<string, object>? adjutantSection, Func<string, string>? unprotectSecret)
    {
        var providerId = AccountConfigJson.ProviderIdProperties
            .Select(name => previous.TryGetValue(name, out var value) ? value?.ToString() : null)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (providerId is null)
            return;

        var section = JsonSerializer.SerializeToElement(adjutantSection ?? new Dictionary<string, object>());
        var record = AccountConfigJson.ReadProviders(section)
            .FirstOrDefault(r => string.Equals(r.Id, providerId, StringComparison.OrdinalIgnoreCase));
        var replacement = Read(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.SerializeToElement(account))!);

        if (AccountConfigJson.WhyProviderLinkIsDropped(replacement, record, unprotectSecret) is { } reason)
        {
            AnsiConsole.MarkupLine(
                $"[yellow]Warning: the account no longer uses provider record '{Markup.Escape(providerId)}', " +
                $"because {Markup.Escape(reason)}. It uses the settings you entered now.[/]");
            AnsiConsole.MarkupLine("[dim]To use the record again, link the account to it in the admin console.[/]");
            return;
        }

        account["ProviderId"] = providerId;
        // The owner's confirmation goes with the link. The CLI never confirms a changed record.
        foreach (var property in AccountConfigJson.ConfirmedProviderProperties)
        {
            if (previous.TryGetValue(property, out var value))
                account[property] = value;
        }
    }
}
