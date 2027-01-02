using Spectre.Console;
using Spectre.Console.Cli;
using Adjutant.Core.Services;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using System.Text.Json;
using System.ComponentModel;

namespace Adjutant.Cli.Commands;

/// <summary>
/// Command to add a new Google Workspace or Gmail account (including custom domains)
/// </summary>
public class AddGoogleAccountCommand : AsyncCommand<AddGoogleAccountCommand.Settings>
{
    private readonly IGoogleAuthenticationService _authService;
    private readonly PasswordProtector _passwordProtector;

    public class Settings : CommandSettings
    {
        [Description("Path to appsettings.json (default: %LOCALAPPDATA%/Adjutant/appsettings.json)")]
        [CommandOption("--config")]
        public string? ConfigPath { get; init; }
    }

    public AddGoogleAccountCommand(IGoogleAuthenticationService authService, PasswordProtector passwordProtector)
    {
        _authService = authService;
        _passwordProtector = passwordProtector;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        AnsiConsole.Write(new FigletText("Adjutant")
            .Centered()
            .Color(Color.Blue));

        AnsiConsole.MarkupLine("[bold]Add Google Account[/]");
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[dim]Supports Gmail (@gmail.com), Google Workspace, and custom domains (e.g., company.com)[/]");
        AnsiConsole.WriteLine();

        // Determine config file path - use shared ConfigurationPaths by default
        var configPath = settings.ConfigPath ?? ConfigurationPaths.GetConfigFilePath();

        // Ensure the directory and default config exist
        if (string.IsNullOrEmpty(settings.ConfigPath))
        {
            var created = ConfigurationPaths.EnsureConfigFileExists();
            if (created)
            {
                AnsiConsole.MarkupLine($"[yellow]Created new configuration file at {configPath}[/]");
                AnsiConsole.WriteLine();
            }
        }
        else if (!File.Exists(configPath))
        {
            AnsiConsole.MarkupLine($"[red]Error: Configuration file not found at {configPath}[/]");
            AnsiConsole.MarkupLine($"[yellow]Default location: {ConfigurationPaths.GetConfigFilePath()}[/]");
            return 1;
        }

        AnsiConsole.MarkupLine($"[dim]Using configuration: {configPath}[/]");
        AnsiConsole.WriteLine();

        // Show setup instructions
        AnsiConsole.MarkupLine("[yellow]Prerequisites:[/]");
        AnsiConsole.MarkupLine("1. Go to https://console.cloud.google.com/apis/credentials");
        AnsiConsole.MarkupLine("2. Create OAuth 2.0 Client ID (Desktop app type)");
        AnsiConsole.MarkupLine("3. Enable Gmail API and Google Calendar API in your project");
        AnsiConsole.MarkupLine("4. Configure OAuth consent screen (can be 'Internal' for Workspace or 'External' for Gmail)");
        AnsiConsole.WriteLine();

        // Prompt for account details
        var accountId = AccountConfigurationEntry.PromptForId("'personal-gmail' or 'work-workspace'");

        var displayName = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Display Name[/] (e.g., 'Personal Gmail' or 'Work Workspace'):")
                .ValidationErrorMessage("[red]Display name is required[/]")
                .Validate(name => !string.IsNullOrWhiteSpace(name)));

        var clientId = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Client ID[/] (from Google Cloud Console):")
                .ValidationErrorMessage("[red]Client ID is required[/]")
                .Validate(cid => !string.IsNullOrWhiteSpace(cid)));

        var clientSecret = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Client Secret[/] (from Google Cloud Console):")
                .Secret()
                .ValidationErrorMessage("[red]Client Secret is required[/]")
                .Validate(cs => !string.IsNullOrWhiteSpace(cs)));

        var domains = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Email Domains[/] (comma-separated, e.g., 'gmail.com' or 'company.com'):")
                .DefaultValue("gmail.com"));

        var priority = AnsiConsole.Prompt(
            new TextPrompt<int>("[green]Priority[/] (higher = preferred, default is 0):")
                .DefaultValue(0));

        var scopes = Adjutant.Core.Constants.GoogleScopes.Default;

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[yellow]Starting authentication...[/]");
        AnsiConsole.MarkupLine("[dim]A browser window will open. Please sign in with your Google account.[/]");
        AnsiConsole.WriteLine();

        try
        {
            // Authenticate
            var success = await AnsiConsole.Status()
                .StartAsync("Authenticating...", async ctx =>
                {
                    return await _authService.AuthenticateInteractiveAsync(
                        clientId,
                        clientSecret,
                        scopes,
                        accountId);
                });

            if (!success)
            {
                AnsiConsole.MarkupLine("[red]Authentication failed.[/]");
                return 1;
            }

            AnsiConsole.MarkupLine("[green]✓ Authentication successful![/]");
            AnsiConsole.WriteLine();

            var domainList = domains.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            var providerConfig = new Dictionary<string, string>
            {
                { "clientId", clientId },
                { "clientSecret", clientSecret }
            };

            var permissions = PermissionPrompt.Prompt("google", providerConfig);

            await AccountConfigurationEntry.WriteAsync(
                configPath, accountId, displayName, "google", domainList, priority, providerConfig, permissions, _passwordProtector.Unprotect);

            // Display summary
            var table = new Table();
            table.AddColumn("Property");
            table.AddColumn("Value");
            table.AddRow("Account ID", accountId);
            table.AddRow("Display Name", displayName);
            table.AddRow("Provider", "google");
            table.AddRow("Permissions", PermissionPrompt.Describe(permissions, "google", providerConfig));
            table.AddRow("Client ID", $"{clientId[..20]}...");
            table.AddRow("Domains", string.Join(", ", domainList));
            table.AddRow("Priority", priority.ToString());
            table.AddRow("Token Cached", "✓ Yes");

            AnsiConsole.Write(table);
            AnsiConsole.WriteLine();

            AnsiConsole.MarkupLine("[green]Account added successfully![/]");
            AnsiConsole.MarkupLine("[dim]You can now use this account with the Adjutant server.[/]");

            return 0;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine($"[red]Error: {ex.Message}[/]");
            return 1;
        }
    }
}
