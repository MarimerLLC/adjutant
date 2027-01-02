using Spectre.Console;
using Spectre.Console.Cli;
using Adjutant.Core.Configuration;
using System.Text.Json;
using System.ComponentModel;

namespace Adjutant.Cli.Commands;

/// <summary>
/// Command to add a new ICS calendar feed account
/// </summary>
public class AddIcsAccountCommand : AsyncCommand<AddIcsAccountCommand.Settings>
{
    public class Settings : CommandSettings
    {
        [Description("Path to appsettings.json (default: %LOCALAPPDATA%/Adjutant/appsettings.json)")]
        [CommandOption("--config")]
        public string? ConfigPath { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        AnsiConsole.Write(new FigletText("Adjutant")
            .Centered()
            .Color(Color.Blue));

        AnsiConsole.MarkupLine("[bold]Add ICS Calendar Feed[/]");
        AnsiConsole.WriteLine();

        // Determine config file path
        var configPath = settings.ConfigPath ?? ConfigurationPaths.GetConfigFilePath();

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
        var accountId = AccountConfigurationEntry.PromptForId("'xebia-calendar'");

        var displayName = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]Display Name[/] (e.g., 'Xebia Calendar (ICS)'):")
                .ValidationErrorMessage("[red]Display name is required[/]")
                .Validate(name => !string.IsNullOrWhiteSpace(name)));

        var icsUrl = AnsiConsole.Prompt(
            new TextPrompt<string>("[green]ICS URL[/] (http or https URL to .ics feed):")
                .ValidationErrorMessage("[red]A valid HTTP/HTTPS URL is required[/]")
                .Validate(url =>
                {
                    if (string.IsNullOrWhiteSpace(url)) return false;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
                    return uri.Scheme == "http" || uri.Scheme == "https";
                }));

        var cacheTtlMinutes = AnsiConsole.Prompt(
            new TextPrompt<int>("[green]Cache TTL[/] (minutes, default 5):")
                .DefaultValue(5)
                .Validate(ttl => ttl > 0));

        var priority = AnsiConsole.Prompt(
            new TextPrompt<int>("[green]Priority[/] (higher = preferred, default is 0):")
                .DefaultValue(0));

        // Optionally validate the URL
        var validate = AnsiConsole.Confirm("[yellow]Validate the ICS URL now?[/]", defaultValue: true);
        if (validate)
        {
            try
            {
                await AnsiConsole.Status()
                    .StartAsync("Fetching ICS feed...", async ctx =>
                    {
                        using var httpClient = new HttpClient();
                        httpClient.Timeout = TimeSpan.FromSeconds(30);
                        var content = await httpClient.GetStringAsync(icsUrl);
                        var calendar = Ical.Net.Calendar.Load(content);
                        AnsiConsole.MarkupLine($"[green]  Parsed {calendar.Events.Count} events from ICS feed[/]");
                    });
                AnsiConsole.MarkupLine("[green]  ICS feed validated successfully![/]");
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLine($"[red]  Warning: Could not validate ICS feed: {ex.Message}[/]");
                if (!AnsiConsole.Confirm("[yellow]Continue anyway?[/]", defaultValue: false))
                    return 1;
            }
        }

        AnsiConsole.WriteLine();

        try
        {
            var providerConfig = new Dictionary<string, string>
            {
                { "IcsUrl", icsUrl },
                { "CacheTtlMinutes", cacheTtlMinutes.ToString() }
            };

            var permissions = PermissionPrompt.Prompt("ics", providerConfig);

            await AccountConfigurationEntry.WriteAsync(
                configPath, accountId, displayName, "ics", [], priority, providerConfig, permissions);

            // Display summary
            var table = new Table();
            table.AddColumn("Property");
            table.AddColumn("Value");
            table.AddRow("Account ID", accountId);
            table.AddRow("Display Name", displayName);
            table.AddRow("Provider", "ics");
            table.AddRow("Permissions", PermissionPrompt.Describe(permissions, "ics", providerConfig));
            table.AddRow("ICS URL", icsUrl.Length > 60 ? icsUrl[..57] + "..." : icsUrl);
            table.AddRow("Cache TTL", $"{cacheTtlMinutes} minutes");
            table.AddRow("Priority", priority.ToString());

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
