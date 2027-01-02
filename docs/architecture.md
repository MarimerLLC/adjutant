# Architecture

## High-Level Architecture

```mermaid
graph TD
    A[AI Assistants<br/>Claude, ChatGPT, Copilot]
    B[Adjutant MCP Server<br/>ModelContextProtocol]
    C[MCP Tools<br/>Account selection and fan-out]
    D[Provider Services<br/>Microsoft Graph, Google, IMAP, EWS, DAV, ICS, JSON]
    G[Account Registry<br/>Configuration]
    H[Credential Storage<br/>Per account]

    A -->|MCP Protocol| B
    B --> C
    C --> G
    C --> D
    D --> H
```

**Important**: While there is one *provider service* per type (M365, Google, Outlook.com and so on), each *account* is a unique entity with its own authentication tokens. For example:
- Two M365 accounts (different tenants) = same provider service, different token caches
- M365 account + Outlook.com account = different provider services, different token caches
- Two Google accounts (different users) = same provider service, different token caches

**Provider ≠ Account**: A provider service can manage multiple accounts, each with isolated credentials.

## Core Components

### 1. MCP Server Interface

Built on the official .NET ModelContextProtocol package:

- **Exposes MCP tools** to AI assistants for unified email/calendar queries
- **Transport**: stdio (`Adjutant.StdioServer`) and HTTP (`Adjutant.HttpServer`)
- **Configuration**: Accounts and server settings in `appsettings.json`, edited with the CLI, the admin console or by hand

See [MCP Tools](mcp-tools.md) for detailed tool definitions.

### 2. Account Registry

Configuration-based mapping of accounts to providers and credentials:

- Supports multiple M365 tenants, Outlook.com, and Google Workspace accounts
- Account metadata:
  - Unique account ID
  - Provider type (microsoft365, outlook.com, google)
  - Display name for user reference
  - Email domains for smart routing
  - Priority, for calls that name no account
  - Provider-specific configuration (tenant ID, client ID, etc.)
- Persisted in JSON configuration files
- Validates account configuration on startup
- Provides account lookup by ID, domain, or criteria

See [Configuration](configuration.md) for examples.

### 3. Account Selection

There is no separate router and no language model involved. Each tool applies fixed rules:

- A call that names an `accountId` uses that account.
- Read tools without an `accountId` run on every enabled account that permits the operation, in parallel.
- Write tools without an `accountId` use one account. `send_email` first looks for accounts whose `domains`
  contain the first recipient's domain. Among the accounts left, the highest `priority` wins, then the
  order in the configuration.

See [MCP Tools](mcp-tools.md) for the details.

### 4. Provider Services

**Key Principle**: One provider service instance manages multiple accounts of that provider type, with strict per-account token isolation.

- **IM365ProviderService**: Microsoft Graph API integration
- **IGoogleProviderService**: Google Workspace API integration
- **IOutlookComProviderService**: Microsoft Graph API for personal accounts
- **IIcsProviderService** / **IJsonCalendarProviderService** / **IImapProviderService**: ICS, JSON, and IMAP providers
- **IDavProviderService**: CalDAV/CardDAV calendar + contacts (iCloud, Nextcloud, Fastmail, …)
- **Provider Service Factory**: Resolves correct provider based on account type

See [Providers](providers.md) for implementation details.

### 5. Credential Manager

Manages per-account token storage and lifecycle:

- **Critical Design Principle**: Token storage is **PER-ACCOUNT**, not per-provider
- Separate authentication instances per account
- Isolated token caches prevent cross-account contamination
- Automatic token refresh per account

See [Authentication](authentication.md) for complete details.

### 6. Aggregation

The read tools merge the results of several accounts. An account that fails is reported in `warnings`
instead of failing the whole call. Questions such as "summarize my unread emails" are answered by the
assistant from these results.

See [MCP Tools](mcp-tools.md) for workflow patterns.

### 7. Logging

Structured logs through `ILogger`. There are no traces or metrics. See [Telemetry](telemetry.md).

## Project Structure

The implementation follows a multi-head architecture to support different MCP transport mechanisms:

### Multiple "Heads" (Host Applications)

MCP servers can be exposed via different transports, requiring separate host applications:

1. **MCP Server Console Application (stdio transport)**
   - Primary transport for desktop AI assistants (Claude Desktop, etc.)
   - Communicates via standard input/output
   - Lightweight, direct process communication

2. **ASP.NET Core Application (HTTP/SSE transport)**
   - Web-based transport for browser-based AI assistants
   - HTTP endpoints for MCP protocol

3. **Account Setup Console Application**
   - Interactive tool for user account configuration and authentication
   - Guides users through OAuth setup for each provider
   - Initializes and validates token storage per account
   - Tests connectivity and permissions
   - Can be run independently before using the MCP server
   - Useful for troubleshooting authentication issues

4. **Future Transports**
   - WebSocket support could be added as another head
   - Each transport requires its own host application

### Core Class Library

All business logic, services, and MCP tool implementations reside in a **shared class library**:

- **Adjutant.Core**
  - MCP tool implementations
  - Provider services (M365, Google, Outlook.com)
  - Account registry and configuration
  - Credential manager
  - Unified data models and interfaces

### Project References

```
Adjutant.StdioServer.csproj (Console - stdio transport)
  └─> References: Adjutant.Core.csproj

Adjutant.HttpServer.csproj (ASP.NET Core - HTTP transport, admin console)
  └─> References: Adjutant.Core.csproj, Adjutant.Auth.csproj

Adjutant.Cli.csproj (Console - account setup)
  └─> References: Adjutant.Core.csproj, Adjutant.Auth.csproj

Adjutant.Auth.csproj (Class Library)
  └─> References: Adjutant.Core.csproj
  └─> Contains: Reading and writing accounts, provider records and sign-in settings

Adjutant.Core.csproj (Class Library)
  └─> Contains: All business logic and services
  └─> No transport-specific code

Adjutant.Tests.csproj (MSTest)
```

This architecture ensures:
- **Code reuse**: All functionality implemented once in the core library
- **Transport flexibility**: Easy to add new transports without duplicating logic
- **Clean separation**: Transport concerns separated from business logic
- **Testability**: Core library can be tested independently of transport mechanisms

## Technical Stack

- **Language**: C# / .NET 10
- **MCP Server Framework**: ModelContextProtocol NuGet package (official .NET implementation)
- **Provider SDKs**:
  - **Microsoft.Graph** (v5.x) - M365 and Outlook.com
  - **Microsoft.Identity.Client** - MSAL authentication
  - **Google.Apis.Gmail.v1** - Gmail API
  - **Google.Apis.Calendar.v3** - Google Calendar API
  - **Google.Apis.PeopleService.v1** - Google People (Contacts) API
  - **Google.Apis.Auth** - Google OAuth 2.0
- **Dependency Injection**: Microsoft.Extensions.DependencyInjection
- **Configuration**: Microsoft.Extensions.Configuration (JSON + environment variables)
- **Logging**: Microsoft.Extensions.Logging
- **Authentication**: OAuth 2.0 with provider-specific implementations
  - Microsoft: MSAL with encrypted token cache
  - Google: GoogleWebAuthorizationBroker with FileDataStore
- **Logging output**: Serilog files, OpenTelemetry log export in the stdio server
- **Async/Parallel**: Native .NET async/await with Task.WhenAll for multi-account aggregation

## SDK Dependencies & Implementation Strategy

### Validated Through Spikes

All three provider integrations have been validated through working spike projects in `spikes/`:

#### Microsoft 365 (M365DirectAccess spike)
- **SDK**: Microsoft.Graph (v5.68.0+), Microsoft.Identity.Client (v4.66.2+)
- **Status**: ✅ Fully validated with multi-tenant support
- **Authentication**: MSAL with encrypted token cache per tenant
- **Key Findings**:
  - Native multi-tenant support using separate MSAL app per tenant
  - Encrypted token cache via MsalCacheHelper (DPAPI on Windows, Keychain on macOS)
  - Works with both work accounts and personal Microsoft accounts
  - No external process dependencies
- **Pattern**: `MultiTenantAuthenticator` manages multiple `IPublicClientApplication` instances

#### Google Workspace (GoogleWorkspace spike)
- **SDK**: Google.Apis.Gmail.v1, Google.Apis.Calendar.v3, Google.Apis.PeopleService.v1, Google.Apis.Auth
- **Status**: ✅ Fully validated with Gmail and Calendar operations
- **Authentication**: OAuth 2.0 via GoogleWebAuthorizationBroker with FileDataStore
- **Key Findings**:
  - Complete Gmail and Calendar API coverage
  - Separate credential storage per user via FileDataStore
  - Browser-based OAuth flow for initial authentication
  - No external dependencies beyond Google SDKs
  - Token refresh automatic
- **Pattern**: `GoogleAuthenticator` → separate `GmailService` and `GoogleCalendarService` instances

#### Outlook.com Personal (OutlookComPersonal spike)
- **SDK**: Microsoft.Graph (same as M365), Microsoft.Identity.Client
- **Status**: ✅ Validated for personal Microsoft accounts
- **Authentication**: MSAL with 'common' tenant for MSA support
- **Key Findings**:
  - Uses same Graph API as M365 but with different auth flow
  - Requires 'common' tenant instead of organization-specific tenant ID
  - Same token cache approach as M365
- **Pattern**: Nearly identical to M365, just different tenant configuration

### Implementation Strategy

Based on spike findings, Adjutant will:

1. **Use Direct SDK Integration** - No external MCP servers or Node.js processes
   - Simpler architecture
   - Better performance
   - Easier debugging and maintenance
   - Consistent with proven spike patterns

2. **Dependency Injection Pattern**:
   ```csharp
   services.AddSingleton<IM365ProviderService, M365ProviderService>();
   services.AddSingleton<IGoogleProviderService, GoogleProviderService>();
   services.AddSingleton<IOutlookComProviderService, OutlookComProviderService>();
   services.AddSingleton<IProviderServiceFactory, ProviderServiceFactory>();
   ```

3. **Multi-Account Management**:
   - Account registry loads from configuration
   - Each provider service maintains dictionary of authentication instances by accountId
   - Provider service factory routes to correct provider based on account type
   - Account ID passed to all provider service methods
   - Provider looks up correct auth instance for that account
   - API calls always include accountId to ensure correct token usage

4. **Authentication Flow** (Per-Account):
   - **First run**: Interactive OAuth **per account** (browser-based)
   - **Subsequent runs**: Silent token acquisition from cache
   - **Token refresh**: Automatic via MSAL/Google SDK
   - **Token expiry**: Provider services handle refresh transparently
   - **Multi-account**: Each account authenticates independently
   - **Isolation**: Account A's authentication failure doesn't affect Account B

5. **Unified Data Models**:
   - Abstract provider differences behind common interfaces
   - `IEmailMessage`, `ICalendarEvent`, `IAccount` interfaces
   - Provider services return unified models
   - MCP tools work with unified models only

## Key Design Principles

1. **Per-Account Isolation**: Every account has its own authentication context and token storage
2. **Provider Independence**: Unified interfaces abstract provider-specific details
3. **Security by Design**: Encrypted token storage, minimal privilege scopes
4. **Parallel Aggregation**: Multi-account queries execute concurrently
5. **Proven Patterns**: Implementation based on validated spike projects
