# Adjutant.Core Class Library

This is the core class library for the Adjutant server implementation, containing all business logic, models, services, and MCP tool implementations.

## Structure

### Models (`/Models`)
- `AccountInfo.cs` - Account configuration model
- `EmailMessage.cs` - Unified email message representation
- `CalendarEvent.cs` - Unified calendar event representation
- `CalendarInfo.cs` - Calendar metadata

### Services (`/Services`)
- `IProviderService.cs` - Base interface for all provider services
- `IProviderServices.cs` - Specific provider interfaces (M365, Google, Outlook.com)
- `IProviderServiceFactory.cs` - Factory for resolving providers
- `IAccountRegistry.cs` - Account management interface

### Providers (`/Providers`)
- `M365ProviderService.cs` - Microsoft 365 provider implementation
- `GoogleProviderService.cs` - Google Workspace provider implementation
- `OutlookComProviderService.cs` - Outlook.com provider implementation
- `ProviderServiceFactory.cs` - Provider factory implementation
- `AccountRegistry.cs` - Account registry implementation

### Tools (`/Tools`)
- `ListAccountsTool.cs` - List all configured accounts
- `GetEmailsTool.cs` - Get emails from one or all accounts
- `SearchEmailsTool.cs` - Search emails across accounts
- `ListCalendarsTool.cs` - List calendars from accounts
- `GetCalendarEventsTool.cs` - Get calendar events
- `SendEmailTool.cs` - Send email with smart routing
- `CreateEventTool.cs` - Create calendar event

### Configuration (`/Configuration`)
- `AdjutantConfiguration.cs` - Root configuration model
- `ServiceCollectionExtensions.cs` - DI registration extensions

## Features

### Multi-Account Support
- Query multiple accounts in parallel
- Account-specific provider isolation
- Smart routing based on email domains

### MCP Tool Implementation
Tools are classes with `[McpServerToolType]` whose methods have `[McpServerTool]`. They return JSON
strings and report errors with `McpException`, which clients see as `isError: true`.

### Provider Pattern
- Unified interface across all providers (M365, Google, Outlook.com)
- Factory pattern for provider resolution

### Dependency Injection
- Full DI support throughout
- Easy registration with `AddAdjutantCore()`
- Scoped and singleton services as appropriate

## Usage

### In StdioServer

```csharp
builder.ConfigureServices((context, services) =>
{
    // Configure settings
    services.Configure<AdjutantConfiguration>(
        context.Configuration.GetSection("Adjutant"));
    
    // Add all Adjutant services
    services.AddAdjutantCore();
    
    // Configure MCP server
    services.AddMcpServer()
        .WithStdioServerTransport();
});
```

### Configuration (appsettings.json)

```json
{
  "Adjutant": {
    "Accounts": [
      {
        "Id": "work-account",
        "DisplayName": "Work M365",
        "Provider": "microsoft365",
        "Domains": ["company.com"],
        "Enabled": true,
        "Priority": 1,
        "ProviderConfig": {
          "TenantId": "...",
          "ClientId": "..."
        }
      }
    ]
  }
}
```

## Architecture

Based on the multi-head architecture pattern:
- **Adjutant.Core** - Shared business logic (this library)
- **Adjutant.StdioServer** - Console app with stdio transport
- **Adjutant.HttpServer** - ASP.NET Core app with HTTP transport and the admin console
- **Adjutant.Cli** - Account setup tool

## Dependencies

- ModelContextProtocol 2.2.0
- Microsoft.Graph 5.68.0
- Microsoft.Identity.Client 4.66.2
- Google.Apis.Gmail.v1 1.69.0.3742
- Google.Apis.Calendar.v3 1.68.0.3592
- Google.Apis.PeopleService.v1 1.69.0.3785
- Google.Apis.Auth 1.69.0
- Microsoft.Extensions.* 10.0.0

## Documentation

See `/docs` folder in repository root for:
- [Architecture](../../docs/architecture.md)
- [MCP Tools](../../docs/mcp-tools.md)
- [Providers](../../docs/providers.md)
- [Configuration](../../docs/configuration.md)
