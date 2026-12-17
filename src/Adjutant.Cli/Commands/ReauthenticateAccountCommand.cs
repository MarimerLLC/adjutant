using Adjutant.Core.Providers;
using Spectre.Console;
using Spectre.Console.Cli;
using Adjutant.Core.Services;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Security;
using System.Text.Json;
using System.ComponentModel;

namespace Adjutant.Cli.Commands;

/// <summary>
/// Command to reauthenticate an existing account without modifying its configuration
/// </summary>
public class ReauthenticateAccountCommand : AsyncCommand<ReauthenticateAccountCommand.Settings>
{
    private readonly IM365AuthenticationService _m365AuthService;
    private readonly IGoogleAuthenticationService _googleAuthService;
    private readonly PasswordProtector _passwordProtector;

    public class Settings : CommandSettings
    {
        [Description("Path to appsettings.json (default: %LOCALAPPDATA%/Adjutant/appsettings.json)")]
        [CommandOption("--config")]
        public string? ConfigPath { get; init; }

        [Description("Account ID to reauthenticate")]
        [CommandArgument(0, "<account-id>")]
        public required string AccountId { get; init; }
    }

    public ReauthenticateAccountCommand(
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

        AnsiConsole.MarkupLine($"[bold]Reauthenticate Account: {settings.AccountId}[/]");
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

            // Look for Adjutant.Accounts in the config
            if (!jsonDoc.RootElement.TryGetProperty("Adjutant", out var adjutantElement) ||
                !adjutantElement.TryGetProperty("Accounts", out var accountsElement))
            {
                AnsiConsole.MarkupLine("[red]Error: No accounts configured.[/]");
                return 1;
            }

            var accounts = accountsElement.Deserialize<List<Dictionary<string, JsonElement>>>();
            var account = accounts?.FirstOrDefault(a =>
                (a.TryGetValue("Id", out var idElem) || a.TryGetValue("id", out idElem)) &&
                AccountConfigJson.AsString(idElem) == settings.AccountId);

            if (account == null)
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

            // Get account details - support both PascalCase and camelCase
            string? provider = null;
            if (account.TryGetValue("Provider", out var provElem) || account.TryGetValue("provider", out provElem))
                provider = AccountConfigJson.AsString(provElem);

            string? displayName = null;
            if (account.TryGetValue("DisplayName", out var nameElem) || account.TryGetValue("displayName", out nameElem))
                displayName = AccountConfigJson.AsString(nameElem);

            // Merge the provider record (ProviderId) as the server does. Stop when it cannot be used.
            var effective = AccountConfigurationEntry.Resolve(account, adjutantElement, _passwordProtector);
            if (AccountConfigurationEntry.ReportIfUnusable(effective))
                return 1;

            // Get provider config - try both PascalCase and camelCase
            if (effective.Status == ProviderLinkStatus.None &&
                !account.ContainsKey("ProviderConfig") && !account.ContainsKey("providerConfig"))
            {
                AnsiConsole.MarkupLine($"[red]Error: Account missing ProviderConfig.[/]");
                return 1;
            }

            var providerConfig = new Dictionary<string, string>(
                effective.Account.ProviderConfig,
                StringComparer.OrdinalIgnoreCase);

            // The other accounts with their records merged, to find who borrows credentials.
            // The secret is not needed for that, so it is not decrypted.
            var allAccounts = (accounts ?? [])
                .Select(a => AccountConfigurationEntry.Resolve(a, adjutantElement, null).Account)
                .ToList();

            // For a OneDrive JSON account, reauthenticate the lender when it can be used.
            if (provider is "json" or "json-calendar")
            {
                var borrower = effective.Account;
                if (CredentialDelegation.GetLenderId(borrower) is { } authAcctId)
                {
                    var refAccount = accounts?.FirstOrDefault(a =>
                        (a.TryGetValue("Id", out var idElem) || a.TryGetValue("id", out idElem)) &&
                        string.Equals(AccountConfigJson.AsString(idElem), authAcctId, StringComparison.OrdinalIgnoreCase));
                    var lenderEffective = refAccount is null
                        ? null
                        : AccountConfigurationEntry.Resolve(refAccount, adjutantElement, _passwordProtector);
                    var lender = lenderEffective?.Account;

                    // A lender whose provider record cannot be used has no credentials to lend.
                    if (lender is not null && !lenderEffective!.IsUsable &&
                        CredentialDelegation.HasSameOwner(borrower, lender.Owner, lender.OrganizationId))
                    {
                        AccountConfigurationEntry.ReportIfUnusable(lenderEffective);
                        return 1;
                    }

                    var problem = CredentialDelegation.CheckLender(borrower, authAcctId, lender);
                    if (problem is not null || lender is null)
                    {
                        AnsiConsole.MarkupLine($"[red]Error: {Markup.Escape(problem ?? "The auth account was not found.")}[/]");
                        return 1;
                    }

                    AnsiConsole.MarkupLine($"[yellow]Reauthenticating '{Markup.Escape(lender.Id)}' for '{Markup.Escape(borrower.Id)}'...[/]");
                    AnsiConsole.WriteLine();
                    return await ReauthenticateMicrosoftAccountAsync(lender, allAccounts);
                }
                else if (providerConfig.TryGetValue("clientId", out _))
                {
                    // JSON account with its own credentials - reauth with Files.Read scope
                    providerConfig.TryGetValue("source", out var source);
                    if (source?.ToLowerInvariant() != "onedrive")
                    {
                        AnsiConsole.MarkupLine($"[yellow]JSON account '{settings.AccountId}' uses a local file source and does not need authentication.[/]");
                        return 0;
                    }

                    return await ReauthenticateJsonOneDriveAccountAsync(settings.AccountId, providerConfig);
                }
                else
                {
                    AnsiConsole.MarkupLine($"[red]Error: JSON account '{settings.AccountId}' has no credentials to reauthenticate.[/]");
                    return 1;
                }
            }

            // Password providers have no OAuth token cache — update the password instead.
            if (provider is "dav" or "caldav" or "carddav" or "imap" or "imap-smtp"
                || ExchangeEwsProviderService.IsExchangeAccountType(provider))
            {
                AnsiConsole.MarkupLine($"[yellow]Provider '{provider}' uses a stored username/password, not OAuth.[/]");
                AnsiConsole.MarkupLine("[dim]Update the password via Admin UI (Edit Account) or re-run " +
                                      (provider is "dav" or "caldav" or "carddav"
                                          ? "add-dav-account"
                                          : ExchangeEwsProviderService.IsExchangeAccountType(provider)
                                              ? "add-exchange-account"
                                              : "the IMAP account form") +
                                      " with the same account ID.[/]");
                AnsiConsole.MarkupLine("[dim]To verify connectivity: test-account " + settings.AccountId + "[/]");
                return 0;
            }

            if (provider is "ics" or "icalendar")
            {
                AnsiConsole.MarkupLine("[yellow]ICS feeds have no credentials to reauthenticate.[/]");
                AnsiConsole.MarkupLine($"[dim]Use: test-account {settings.AccountId}[/]");
                return 0;
            }

            // Support M365, Outlook.com, and Google accounts
            if (string.IsNullOrEmpty(provider) ||
                (provider != "microsoft365" && provider != "outlook.com" && provider != "google"))
            {
                AnsiConsole.MarkupLine($"[red]Error: Unsupported provider '{provider}'.[/]");
                AnsiConsole.MarkupLine($"[dim]Supported OAuth reauth: microsoft365, outlook.com, google, json (OneDrive).[/]");
                AnsiConsole.MarkupLine($"[dim]For dav/imap: update the password in config or Admin UI, then run test-account.[/]");
                return 1;
            }

            AnsiConsole.MarkupLine($"[dim]Account: {displayName ?? settings.AccountId}[/]");
            AnsiConsole.MarkupLine($"[dim]Provider: {provider}[/]");
            AnsiConsole.WriteLine();

            if (provider == "google")
            {
                return await ReauthenticateGoogleAccountAsync(settings.AccountId, providerConfig);
            }
            else
            {
                return await ReauthenticateMicrosoftAccountAsync(effective.Account, allAccounts);
            }
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error: {ex.Message}[/]");
            return 1;
        }
    }

    private async Task<int> ReauthenticateMicrosoftAccountAsync(AccountInfo account, IReadOnlyList<AccountInfo> allAccounts)
    {
        var accountId = account.Id;
        var provider = account.Provider.Length > 0 ? account.Provider : "outlook.com";
        account.ProviderConfig.TryGetValue("tenantId", out var tenantId);
        account.ProviderConfig.TryGetValue("clientId", out var clientId);

        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(clientId))
        {
            AnsiConsole.MarkupLine($"[red]Error: Account missing tenantId or clientId.[/]");
            return 1;
        }

        // The same rule as the server: scopes that the account or its provider record sets are the
        // limit. Without them, the base scopes, plus Files.Read when JSON calendar accounts borrow
        // this account's credentials.
        var hasBorrowers = CredentialDelegation.FindBorrowers(allAccounts, account).Count > 0;
        var scopes = Adjutant.Core.Providers.AccountScopes.ForMicrosoftSignIn(account, hasBorrowers);
        if (hasBorrowers)
        {
            AnsiConsole.MarkupLine(Adjutant.Core.Providers.AccountScopes.IncludesFilesRead(scopes)
                ? "[yellow]Including Files.Read scope (needed by JSON calendar accounts using this account's credentials).[/]"
                : "[yellow]Warning: JSON calendar accounts use this account's credentials, but its scopes do not include " +
                  "Files.Read. Add Files.Read to the scopes of the account or its provider record to let them read OneDrive.[/]");
        }

        if (provider == "outlook.com")
        {
            // Outlook.com uses Device Code Flow
            AnsiConsole.MarkupLine("[yellow]Starting Device Code authentication...[/]");
            AnsiConsole.MarkupLine("[dim]Outlook.com/MSA accounts require Device Code Flow.[/]");
            AnsiConsole.WriteLine();

            var token = await _m365AuthService.AuthenticateWithDeviceCodeAsync(
                tenantId,
                clientId,
                scopes,
                accountId,
                async (message) =>
                {
                    AnsiConsole.MarkupLine($"[yellow]{message}[/]");
                    await Task.CompletedTask;
                });

            AnsiConsole.MarkupLine("[green]✓ Reauthentication successful![/]");
        }
        else
        {
            // M365 uses interactive browser authentication
            AnsiConsole.MarkupLine("[yellow]Starting interactive authentication...[/]");
            AnsiConsole.MarkupLine("[dim]A browser window will open. Please sign in with your Microsoft 365 account.[/]");
            AnsiConsole.WriteLine();

            var token = await AnsiConsole.Status()
                .StartAsync("Authenticating...", async ctx =>
                {
                    return await _m365AuthService.AuthenticateInteractiveAsync(
                        tenantId,
                        clientId,
                        scopes,
                        accountId);
                });

            AnsiConsole.MarkupLine("[green]✓ Reauthentication successful![/]");
        }

        AnsiConsole.WriteLine();

        var table = new Table();
        table.AddColumn("Property");
        table.AddColumn("Value");
        table.AddRow("Account ID", accountId);
        table.AddRow("Provider", provider);
        table.AddRow("Status", "[green]Authenticated[/]");
        table.AddRow("Token Cached", "✓ Yes");

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();

        AnsiConsole.MarkupLine("[dim]Token cache has been refreshed. The account is ready to use.[/]");

        return 0;
    }

    private async Task<int> ReauthenticateJsonOneDriveAccountAsync(string accountId, Dictionary<string, string> providerConfig)
    {
        providerConfig.TryGetValue("tenantId", out var tenantId);
        providerConfig.TryGetValue("clientId", out var clientId);

        if (string.IsNullOrEmpty(tenantId) || string.IsNullOrEmpty(clientId))
        {
            AnsiConsole.MarkupLine($"[red]Error: Account missing tenantId or clientId.[/]");
            return 1;
        }

        var scopes = new[] { "Files.Read" };

        AnsiConsole.MarkupLine("[yellow]Starting Device Code authentication for OneDrive access...[/]");
        AnsiConsole.WriteLine();

        await _m365AuthService.AuthenticateWithDeviceCodeAsync(
            tenantId,
            clientId,
            scopes,
            accountId,
            async (message) =>
            {
                AnsiConsole.MarkupLine($"[yellow]{message}[/]");
                await Task.CompletedTask;
            });

        AnsiConsole.MarkupLine("[green]Reauthentication successful![/]");
        AnsiConsole.WriteLine();

        var table = new Table();
        table.AddColumn("Property");
        table.AddColumn("Value");
        table.AddRow("Account ID", accountId);
        table.AddRow("Provider", "json (OneDrive)");
        table.AddRow("Scopes", "Files.Read");
        table.AddRow("Status", "[green]Authenticated[/]");

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();

        AnsiConsole.MarkupLine("[dim]Token cache has been refreshed. The account is ready to use.[/]");

        return 0;
    }

    private async Task<int> ReauthenticateGoogleAccountAsync(string accountId, Dictionary<string, string> providerConfig)
    {
        providerConfig.TryGetValue("clientId", out var clientId);
        providerConfig.TryGetValue("clientSecret", out var clientSecret);

        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
        {
            AnsiConsole.MarkupLine($"[red]Error: Account missing clientId or clientSecret.[/]");
            return 1;
        }

        var scopes = Adjutant.Core.Constants.GoogleScopes.Default;

        AnsiConsole.MarkupLine("[yellow]Starting authentication...[/]");
        AnsiConsole.MarkupLine("[dim]A browser window will open. Please sign in with your Google account.[/]");
        AnsiConsole.WriteLine();

        var success = await AnsiConsole.Status()
            .StartAsync("Authenticating...", async ctx =>
            {
                return await _googleAuthService.AuthenticateInteractiveAsync(
                    clientId,
                    clientSecret,
                    scopes,
                    accountId);
            });

        if (!success)
        {
            AnsiConsole.MarkupLine("[red]Reauthentication failed.[/]");
            return 1;
        }

        AnsiConsole.MarkupLine("[green]✓ Reauthentication successful![/]");
        AnsiConsole.WriteLine();

        var table = new Table();
        table.AddColumn("Property");
        table.AddColumn("Value");
        table.AddRow("Account ID", accountId);
        table.AddRow("Provider", "google");
        table.AddRow("Status", "[green]Authenticated[/]");
        table.AddRow("Token Cached", "✓ Yes");

        AnsiConsole.Write(table);
        AnsiConsole.WriteLine();

        AnsiConsole.MarkupLine("[dim]Token cache has been refreshed. The account is ready to use.[/]");

        return 0;
    }
}
