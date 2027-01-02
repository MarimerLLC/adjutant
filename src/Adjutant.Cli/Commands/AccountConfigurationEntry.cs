using System.Text.Json;
using Adjutant.Auth;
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

    /// <summary>Asks for an account ID, with the same rule as the console and the admin API.</summary>
    /// <param name="example">Shown in the prompt, for example <c>'work-account'</c>.</param>
    public static string PromptForId(string example) =>
        AnsiConsole.Prompt(new TextPrompt<string>($"[green]Account ID[/] (e.g., {example}):")
            .Validate(id => AccountValidation.ValidateAccountId(id) is (false, var error)
                ? ValidationResult.Error($"[red]{Markup.Escape(error!)}[/]")
                : ValidationResult.Success()));

    /// <summary>
    /// Finds the accounts in the file, whatever the case of the section names, as the server's
    /// configuration binder does.
    /// </summary>
    public static bool TryGetAccounts(JsonElement root, out JsonElement adjutantSection, out JsonElement accounts)
    {
        accounts = default;
        return TryGetSection(root, "Adjutant", out adjutantSection) &&
            TryGetSection(adjutantSection, "Accounts", out accounts);

        static bool TryGetSection(JsonElement parent, string name, out JsonElement section)
        {
            section = parent.ValueKind == JsonValueKind.Object
                ? parent.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value
                : default;
            return section.ValueKind != JsonValueKind.Undefined;
        }
    }

    /// <summary>
    /// Adds or replaces an account in appsettings.json. Call it after the last prompt: it reads the
    /// file right before it writes, so that nothing saved while a prompt was open is lost.
    /// </summary>
    /// <param name="unprotectSecret">Decrypts a record's client secret, to compare it with a new one.</param>
    public static async Task WriteAsync(
        string configPath,
        string accountId,
        string displayName,
        string provider,
        List<string> domains,
        int priority,
        Dictionary<string, string> providerConfig,
        AccountPermissions permissions,
        Func<string, string>? unprotectSecret = null)
    {
        var config = Deserialize<Dictionary<string, object>>(await File.ReadAllTextAsync(configPath));

        // Use the spelling that the file has. A second section would make it unloadable.
        var adjutantKey = FindKey(config, "Adjutant");
        var adjutantSection = config.TryGetValue(adjutantKey, out var section)
            ? Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(section))
            : [];
        var accountsKey = FindKey(adjutantSection, "Accounts");
        var accounts = adjutantSection.TryGetValue(accountsKey, out var list)
            ? Deserialize<List<Dictionary<string, object>>>(JsonSerializer.Serialize(list))
            : [];

        var account = new Dictionary<string, object>
        {
            ["Id"] = accountId,
            ["DisplayName"] = displayName,
            ["Provider"] = provider,
            ["Enabled"] = true,
            ["Priority"] = priority,
            ["Domains"] = domains,
            ["ProviderConfig"] = providerConfig,
            ["Permissions"] = PermissionPrompt.ToConfigNode(permissions)
        };
        AddOrReplace(accounts, accountId, account, adjutantSection, unprotectSecret);

        adjutantSection[accountsKey] = accounts;
        config[adjutantKey] = adjutantSection;
        await ConfigFile.WriteAsync(configPath, JsonSerializer.Serialize(config, WriteOptions));

        AnsiConsole.MarkupLine($"[green]✓ Configuration updated at {Markup.Escape(configPath)}[/]");
        AnsiConsole.WriteLine();
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static T Deserialize<T>(string json) where T : new() => JsonSerializer.Deserialize<T>(json) ?? new T();

    private static string FindKey(Dictionary<string, object> section, string name) =>
        section.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;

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
