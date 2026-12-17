using Spectre.Console;
using Spectre.Console.Cli;
using Adjutant.Core.Configuration;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using System.Text.Json;
using System.ComponentModel;

namespace Adjutant.Cli.Commands;

/// <summary>
/// Command to remove an account from the configuration
/// </summary>
public class RemoveAccountCommand : AsyncCommand<RemoveAccountCommand.Settings>
{
    private readonly IM365AuthenticationService _m365AuthService;
    private readonly IGoogleAuthenticationService _googleAuthService;
    private readonly PasswordProtector _passwordProtector;

    public class Settings : CommandSettings
    {
        [Description("Path to appsettings.json (default: %LOCALAPPDATA%/Adjutant/appsettings.json)")]
        [CommandOption("--config")]
        public string? ConfigPath { get; init; }

        [Description("Account ID to remove")]
        [CommandArgument(0, "<account-id>")]
        public required string AccountId { get; init; }

        [Description("Force removal without confirmation")]
        [CommandOption("-f|--force")]
        public bool Force { get; init; }
    }

    public RemoveAccountCommand(
        IM365AuthenticationService m365AuthService,
        IGoogleAuthenticationService googleAuthService,
        PasswordProtector passwordProtector)
    {
        _m365AuthService = m365AuthService;
        _googleAuthService = googleAuthService;
        _passwordProtector = passwordProtector;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        AnsiConsole.Write(new FigletText("Adjutant")
            .Centered()
            .Color(Color.Blue));

        AnsiConsole.MarkupLine($"[bold]Remove Account: {settings.AccountId}[/]");
        AnsiConsole.WriteLine();

        // Determine config file path - use shared ConfigurationPaths by default
        var configPath = settings.ConfigPath ?? ConfigurationPaths.GetConfigFilePath();

        if (!File.Exists(configPath))
        {
            AnsiConsole.MarkupLine($"[red]Error: Configuration file not found at {configPath}[/]");
            AnsiConsole.MarkupLine($"[yellow]Default location: {ConfigurationPaths.GetConfigFilePath()}[/]");
            return 1;
        }

        AnsiConsole.MarkupLine($"[dim]Using configuration: {configPath}[/]");
        AnsiConsole.WriteLine();

        try
        {
            // Load configuration
            var jsonString = await File.ReadAllTextAsync(configPath);
            var jsonDoc = JsonDocument.Parse(jsonString);
            var root = jsonDoc.RootElement;

            // Look for Adjutant.Accounts in the config
            if (!root.TryGetProperty("Adjutant", out var adjutantElement) ||
                !adjutantElement.TryGetProperty("Accounts", out var accountsElement))
            {
                AnsiConsole.MarkupLine("[red]Error: No accounts configured.[/]");
                return 1;
            }

            var accounts = accountsElement.Deserialize<List<Dictionary<string, JsonElement>>>();
            var accountIndex = accounts?.FindIndex(a =>
                (a.TryGetValue("Id", out var idElem) || a.TryGetValue("id", out idElem)) &&
                AccountConfigJson.AsString(idElem) == settings.AccountId) ?? -1;

            if (accountIndex < 0 || accounts == null)
            {
                AnsiConsole.MarkupLine($"[red]Error: Account '{settings.AccountId}' not found.[/]");
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine("[dim]Available accounts:[/]");
                if (accounts != null)
                {
                    foreach (var acc in accounts)
                    {
                        if (acc.TryGetValue("id", out var id) || acc.TryGetValue("Id", out id))
                        {
                            AnsiConsole.MarkupLine($"  - {AccountConfigJson.AsString(id)}");
                        }
                    }
                }
                return 1;
            }

            var account = accounts[accountIndex];
            var owned = TryGetElement(account, out var owner, "Owner", "owner") && owner.ValueKind != JsonValueKind.Null;

            // Get account details - support both PascalCase and camelCase
            string? provider = null;
            if (account.TryGetValue("Provider", out var provElem) || account.TryGetValue("provider", out provElem))
                provider = AccountConfigJson.AsString(provElem);

            string? displayName = null;
            if (account.TryGetValue("DisplayName", out var nameElem) || account.TryGetValue("displayName", out nameElem))
                displayName = AccountConfigJson.AsString(nameElem);

            AnsiConsole.MarkupLine($"[dim]Account: {displayName ?? settings.AccountId}[/]");
            AnsiConsole.MarkupLine($"[dim]Provider: {provider}[/]");
            AnsiConsole.WriteLine();

            // Check if account is logged in. Merge the provider record (ProviderId) as the server does.
            var effective = AccountConfigurationEntry.Resolve(account, adjutantElement, _passwordProtector);
            bool isLoggedIn;
            if (owned)
            {
                isLoggedIn = false;
            }
            else if (AccountConfigJson.DescribeProviderProblem(effective) is { } problem)
            {
                // The record cannot be used, so the sign-in cannot be checked. Removing the account
                // is still allowed. Offer to clear the token caches that exist on this machine.
                AnsiConsole.MarkupLine($"[yellow]Cannot check the sign-in: {Markup.Escape(problem)}.[/]");
                isLoggedIn = HasCachedCredentials(settings.AccountId, provider ?? "");
            }
            else
            {
                isLoggedIn = await CheckIfLoggedInAsync(effective, settings.AccountId, provider ?? "");
            }

            if (isLoggedIn)
            {
                AnsiConsole.MarkupLine("[yellow]Warning: This account is currently logged in.[/]");
                AnsiConsole.WriteLine();

                if (!settings.Force)
                {
                    var choice = AnsiConsole.Prompt(
                        new SelectionPrompt<string>()
                            .Title("What would you like to do?")
                            .AddChoices(new[]
                            {
                                "Logout and remove account",
                                "Remove account only (leave cached credentials)",
                                "Cancel"
                            }));

                    if (choice == "Cancel")
                    {
                        AnsiConsole.MarkupLine("[dim]Removal cancelled.[/]");
                        return 0;
                    }

                    if (choice == "Logout and remove account")
                    {
                        AnsiConsole.WriteLine();
                        ClearCredentials(settings.AccountId, provider ?? "");
                    }
                }
                else
                {
                    // Force mode - logout and remove
                    ClearCredentials(settings.AccountId, provider ?? "");
                }
            }
            else if (!settings.Force)
            {
                // Confirm removal
                var confirm = AnsiConsole.Confirm($"Are you sure you want to remove [yellow]{settings.AccountId}[/]?");
                if (!confirm)
                {
                    AnsiConsole.MarkupLine("[dim]Removal cancelled.[/]");
                    return 0;
                }
            }

            AnsiConsole.WriteLine();

            // Remove from config and save
            if (owned)
                ConfigurationPaths.DeleteAccountCredentialFiles(settings.AccountId);
            await RemoveAccountFromConfigAsync(configPath, root, accounts, accountIndex);

            AnsiConsole.MarkupLine($"[green]✓ Successfully removed account '{settings.AccountId}'[/]");
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[dim]Run 'list-accounts' to see remaining accounts.[/]");

            return 0;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error: {ex.Message}[/]");
            return 1;
        }
    }

    /// <param name="effective">The account with its provider record merged.</param>
    private async Task<bool> CheckIfLoggedInAsync(EffectiveAccount effective, string accountId, string provider)
    {
        try
        {
            var providerConfig = effective.Account.ProviderConfig;
            if (providerConfig.Count == 0)
            {
                return false;
            }

            if (provider == "google")
            {
                return await CheckGoogleCredentialAsync(accountId, providerConfig);
            }
            else if (provider == "microsoft365" || provider == "outlook.com")
            {
                return await CheckMicrosoftCredentialAsync(accountId, providerConfig);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> CheckMicrosoftCredentialAsync(string accountId, Dictionary<string, string> providerConfig)
    {
        if (!providerConfig.TryGetValue("TenantId", out var tenantId))
            providerConfig.TryGetValue("tenantId", out tenantId);
        if (!providerConfig.TryGetValue("ClientId", out var clientId))
            providerConfig.TryGetValue("clientId", out clientId);

        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(clientId))
            return false;

        var scopes = new[] { "Mail.Read", "Calendars.ReadWrite" };
        var token = await _m365AuthService.GetTokenSilentlyAsync(tenantId, clientId, scopes, accountId);
        return token != null;
    }

    private async Task<bool> CheckGoogleCredentialAsync(string accountId, Dictionary<string, string> providerConfig)
    {
        if (!providerConfig.TryGetValue("ClientId", out var clientId))
            providerConfig.TryGetValue("clientId", out clientId);
        if (!providerConfig.TryGetValue("ClientSecret", out var clientSecret))
            providerConfig.TryGetValue("clientSecret", out clientSecret);

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
            return false;

        var scopes = Adjutant.Core.Constants.GoogleScopes.ReadOnly;

        return await _googleAuthService.HasValidCredentialAsync(clientId, clientSecret, scopes, accountId);
    }

    /// <summary>True when this machine has a token cache for the account.</summary>
    private static bool HasCachedCredentials(string accountId, string provider)
    {
        try
        {
            var microsoft = provider is not "google" && ConfigurationPaths.HasMsalTokenCache(accountId);
            var google = provider is not ("microsoft365" or "outlook.com") &&
                Directory.Exists(ConfigurationPaths.GetGoogleCredentialsDirectory(accountId));
            return microsoft || google;
        }
        catch
        {
            return false;
        }
    }

    private void ClearCredentials(string accountId, string provider)
    {
        if (provider == "google")
        {
            ClearGoogleCredentials(accountId);
        }
        else if (provider == "microsoft365" || provider == "outlook.com")
        {
            ClearMicrosoftCredentials(accountId);
        }
        else
        {
            // Try both
            ClearMicrosoftCredentials(accountId);
            ClearGoogleCredentials(accountId);
        }
    }

    private void ClearMicrosoftCredentials(string accountId)
    {
        try
        {
            if (!ConfigurationPaths.HasMsalTokenCache(accountId))
                return;

            // Clears the platform store too: on macOS the tokens are in the Keychain, not the file.
            ConfigurationPaths.DeleteMsalTokenCache(accountId);
            AnsiConsole.MarkupLine($"[dim]Deleted Microsoft token cache: {Markup.Escape(Path.GetFileName(ConfigurationPaths.GetMsalCachePath(accountId)))}[/]");
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[yellow]Warning: Failed to delete Microsoft token cache: {Markup.Escape(ex.Message)}[/]");
        }
    }

    private void ClearGoogleCredentials(string accountId)
    {
        var credPath = ConfigurationPaths.GetGoogleCredentialsDirectory(accountId);

        if (Directory.Exists(credPath))
        {
            try
            {
                Directory.Delete(credPath, true);
                AnsiConsole.MarkupLine($"[dim]Deleted Google credential cache: google/{accountId}/[/]");
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[yellow]Warning: Failed to delete Google credential cache: {ex.Message}[/]");
            }
        }
    }

    private async Task RemoveAccountFromConfigAsync(
        string configPath,
        JsonElement root,
        List<Dictionary<string, JsonElement>> accounts,
        int accountIndex)
    {
        // Remove the account
        accounts.RemoveAt(accountIndex);

        // Rebuild config structure
        var configDict = JsonSerializer.Deserialize<Dictionary<string, object>>(root.GetRawText())
            ?? new Dictionary<string, object>();

        Dictionary<string, object> adjutantSection;
        if (configDict.TryGetValue("Adjutant", out var adjutantObj))
        {
            var sectionJson = JsonSerializer.Serialize(adjutantObj);
            adjutantSection = JsonSerializer.Deserialize<Dictionary<string, object>>(sectionJson)
                ?? new Dictionary<string, object>();
        }
        else
        {
            adjutantSection = new Dictionary<string, object>();
        }

        // Convert accounts back - need to serialize/deserialize to get proper object types
        var accountsAsObjects = new List<Dictionary<string, object>>();
        foreach (var acc in accounts)
        {
            var accDict = new Dictionary<string, object>();
            foreach (var kvp in acc)
            {
                accDict[kvp.Key] = JsonSerializer.Deserialize<object>(kvp.Value.GetRawText())!;
            }
            accountsAsObjects.Add(accDict);
        }

        adjutantSection["Accounts"] = accountsAsObjects;
        configDict["Adjutant"] = adjutantSection;

        // Write back to file with formatting
        var options = new JsonSerializerOptions
        {
            WriteIndented = true
        };
        var updatedJson = JsonSerializer.Serialize(configDict, options);
        await File.WriteAllTextAsync(configPath, updatedJson);

        AnsiConsole.MarkupLine($"[dim]Updated configuration: {configPath}[/]");
    }

    private static bool TryGetElement(Dictionary<string, JsonElement> dict, out JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (dict.TryGetValue(name, out element))
                return true;
        }
        element = default;
        return false;
    }
}
