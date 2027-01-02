using Spectre.Console;
using Spectre.Console.Cli;
using Adjutant.Core.Services;
using Adjutant.Core.Configuration;
using System.Text.Json;
using System.ComponentModel;

namespace Adjutant.Cli.Commands;

/// <summary>
/// Command to add a new Outlook.com personal account
/// </summary>
public class AddOutlookComAccountCommand : AsyncCommand<AddOutlookComAccountCommand.Settings>
{
    private readonly IM365AuthenticationService _authService;

    public class Settings : CommandSettings
    {
        [Description("Path to appsettings.json (default: %LOCALAPPDATA%/Adjutant/appsettings.json)")]
        [CommandOption("--config")]
        public string? ConfigPath { get; init; }
    }

    public AddOutlookComAccountCommand(IM365AuthenticationService authService)
    {
        _authService = authService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        AnsiConsole.Write(new FigletText("Adjutant")
            .Centered()
            .Color(Color.Blue));

        AnsiConsole.MarkupLine("[bold]Add Outlook.com Personal Account[/]");
        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[dim]Outlook.com accounts are personal Microsoft accounts (MSA) like @outlook.com, @hotmail.com, @live.com[/]");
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

        // Prompt for account details
        var accountId = AccountConfigurationEntry.PromptForId("'personal-outlook'");

        var displayName = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Display Name[/] (e.g., 'Personal Outlook'):")
                .ValidationErrorMessage("[red]Display name is required[/]")
                .Validate(name => !string.IsNullOrWhiteSpace(name)));

        var clientId = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Client ID[/] (App registration client ID from Azure portal):")
                .ValidationErrorMessage("[red]Client ID is required[/]")
                .Validate(cid => !string.IsNullOrWhiteSpace(cid)));

        // Outlook.com uses "consumers" tenant for personal accounts only
        // or "common" to support both personal and work accounts
        var tenantChoice = AnsiConsole.Prompt(
            new SelectionPrompt<string>()
                .Title("[green]Tenant Type[/]")
                .AddChoices(new[] {
                    "consumers - Personal Microsoft accounts only (recommended for Outlook.com)",
                    "common - Both personal and organizational accounts"
                }));
        
        var tenantId = tenantChoice.StartsWith("consumers") ? "consumers" : "common";

        var domains = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Email Domains[/] (comma-separated, e.g., 'outlook.com,hotmail.com,live.com'):")
                .DefaultValue("outlook.com,hotmail.com,live.com"));

        var priority = AnsiConsole.Prompt(
            new TextPrompt<int>("[green]Priority[/] (higher = preferred, default is 0):")
                .DefaultValue(0));

        var scopes = Adjutant.Core.Constants.OutlookComScopes.WithFiles;

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[yellow]Starting Device Code authentication...[/]");
        AnsiConsole.MarkupLine("[dim]Outlook.com/MSA accounts require Device Code Flow.[/]");
        AnsiConsole.WriteLine();

        try
        {
            // Authenticate using Device Code Flow for MSA/consumer accounts
            var token = await _authService.AuthenticateWithDeviceCodeAsync(
                tenantId,
                clientId,
                scopes,
                accountId,
                async (message) =>
                {
                    // Display the device code message to the user
                    AnsiConsole.MarkupLine($"[yellow]{message}[/]");
                    await Task.CompletedTask;
                });

            AnsiConsole.MarkupLine("[green]✓ Authentication successful![/]");
            AnsiConsole.WriteLine();

            var domainList = domains.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            var providerConfig = new Dictionary<string, string>
            {
                { "tenantId", tenantId },
                { "clientId", clientId }
            };

            var permissions = PermissionPrompt.Prompt("outlook.com", providerConfig);

            await AccountConfigurationEntry.WriteAsync(
                configPath, accountId, displayName, "outlook.com", domainList, priority, providerConfig, permissions);

            // Display summary
            var table = new Table();
            table.AddColumn("Property");
            table.AddColumn("Value");
            table.AddRow("Account ID", accountId);
            table.AddRow("Display Name", displayName);
            table.AddRow("Provider", "outlook.com");
            table.AddRow("Permissions", PermissionPrompt.Describe(permissions, "outlook.com", providerConfig));
            table.AddRow("Tenant", tenantId);
            table.AddRow("Client ID", clientId);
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
