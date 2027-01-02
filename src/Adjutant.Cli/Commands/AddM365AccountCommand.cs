using Spectre.Console;
using Spectre.Console.Cli;
using Adjutant.Core.Services;
using Adjutant.Core.Configuration;
using System.Text.Json;
using System.ComponentModel;

namespace Adjutant.Cli.Commands;

/// <summary>
/// Command to add a new M365 account
/// </summary>
public class AddM365AccountCommand : AsyncCommand<AddM365AccountCommand.Settings>
{
    private readonly IM365AuthenticationService _authService;

    public class Settings : CommandSettings
    {
        [Description("Path to appsettings.json (default: %LOCALAPPDATA%/Adjutant/appsettings.json)")]
        [CommandOption("--config")]
        public string? ConfigPath { get; init; }
    }

    public AddM365AccountCommand(IM365AuthenticationService authService)
    {
        _authService = authService;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        AnsiConsole.Write(new FigletText("Adjutant")
            .Centered()
            .Color(Color.Blue));

        AnsiConsole.MarkupLine("[bold]Add Microsoft 365 Account[/]");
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
        var accountId = AccountConfigurationEntry.PromptForId("'work-account'");

        var displayName = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Display Name[/] (e.g., 'Work Account'):")
                .ValidationErrorMessage("[red]Display name is required[/]")
                .Validate(name => !string.IsNullOrWhiteSpace(name)));

        var tenantId = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Tenant ID[/] (Azure AD tenant ID):")
                .ValidationErrorMessage("[red]Tenant ID is required[/]")
                .Validate(tid => !string.IsNullOrWhiteSpace(tid)));

        var clientId = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Client ID[/] (App registration client ID):")
                .ValidationErrorMessage("[red]Client ID is required[/]")
                .Validate(cid => !string.IsNullOrWhiteSpace(cid)));

        var domains = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Email Domains[/] (comma-separated, e.g., 'company.com,example.com'):")
                .AllowEmpty());

        var priority = AnsiConsole.Prompt(
            new TextPrompt<int>("[green]Priority[/] (higher = preferred, default is 0):")
                .DefaultValue(0));

        var defaultScopes = string.Join(",", Adjutant.Core.Constants.M365Scopes.WithFiles);
        var scopesInput = AnsiConsole.Prompt(
            new TextPrompt<string>(
                "[green]Scopes[/] (comma-separated Graph permissions, or leave default for mail+calendar+contacts+files):")
                .DefaultValue(defaultScopes)
                .ShowDefaultValue(false)
                .ValidationErrorMessage("[red]Enter at least one scope, or press Enter to accept the default[/]")
                .Validate(input =>
                    input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > 0));

        var scopes = scopesInput.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        AnsiConsole.WriteLine();
        AnsiConsole.MarkupLine("[yellow]Starting authentication...[/]");
        AnsiConsole.MarkupLine("[dim]A browser window will open. Please sign in with your Microsoft 365 account.[/]");
        AnsiConsole.WriteLine();

        try
        {
            // Authenticate
            var token = await AnsiConsole.Status()
                .StartAsync("Authenticating...", async ctx =>
                {
                    return await _authService.AuthenticateInteractiveAsync(
                        tenantId,
                        clientId,
                        scopes,
                        accountId);
                });

            AnsiConsole.MarkupLine("[green]✓ Authentication successful![/]");
            AnsiConsole.WriteLine();

            var domainList = domains.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();

            var providerConfig = new Dictionary<string, string>
            {
                { "TenantId", tenantId },
                { "ClientId", clientId },
                { "Scopes", string.Join(",", scopes) }
            };

            var permissions = PermissionPrompt.Prompt("microsoft365", providerConfig);

            await AccountConfigurationEntry.WriteAsync(
                configPath, accountId, displayName, "microsoft365", domainList, priority, providerConfig, permissions);

            // Display summary
            var table = new Table();
            table.AddColumn("Property");
            table.AddColumn("Value");
            table.AddRow("Account ID", accountId);
            table.AddRow("Display Name", displayName);
            table.AddRow("Provider", "microsoft365");
            table.AddRow("Permissions", PermissionPrompt.Describe(permissions, "microsoft365", providerConfig));
            table.AddRow("Tenant ID", tenantId);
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
