# Adjutant Project Context

## Project Overview

Adjutant is a Model Context Protocol (MCP) server written in C# / .NET that provides AI assistants (Claude, ChatGPT, GitHub Copilot) with unified access to multiple email, calendar, and contact accounts simultaneously across Microsoft 365 (multiple tenants), Outlook.com, and Google Workspace.

## Core Problem

Professionals working with multiple organizations need to manage:
- Multiple Microsoft 365 tenants (different work accounts)
- Personal Outlook.com accounts
- Google Workspace accounts

Currently, no AI assistant can access all these services simultaneously in a multi-tenant scenario. This project solves that problem.

## Key Capabilities

- Multi-account authentication and management
- Email operations (read, search, send)
- Calendar operations (read, create events)
- Contact operations (read, search, create, update, delete)
- Unified view aggregation across all accounts

## Architecture Principles

- **Provider ≠ Account**: One provider service (M365, Google, Outlook.com) manages multiple accounts with isolated credentials
- **Per-Account Isolation**: Every account has its own authentication context and encrypted token storage
- **Security First**: Encrypted tokens, minimal privilege scopes, no personal data in logs
- **MCP Native**: Uses ModelContextProtocol NuGet package for official .NET MCP implementation

## Technical Stack

- **Language**: C# / .NET 10
- **MCP Framework**: ModelContextProtocol NuGet package
- **Provider SDKs**: Microsoft.Graph, Google.Apis.Gmail/Calendar/PeopleService
- **Authentication**: OAuth 2.0 with MSAL (Microsoft) and Google OAuth
- **Logging**: `ILogger` with Serilog files; OpenTelemetry log export in the stdio server
- **Tests**: MSTest with Rocks for mocks

## Account Selection

Each tool applies fixed rules; no language model is involved:

1. **Explicit `accountId`**: use that account
2. **Read tools without one**: query all enabled accounts that permit the operation
3. **Write tools without one**: `send_email` prefers accounts whose `domains` match the recipient; then the highest `Priority` wins

## Authentication & Security

- **Per-Account Token Storage**: Separate encrypted cache per account
- **Microsoft**: MSAL with DPAPI encryption (Windows), Keychain (macOS)
- **Google**: FileDataStore with per-account directory isolation
- **Cross-Account Protection**: Token contamination prevention
- **Automatic Refresh**: Per-account token lifecycle management

## Target Audience

- Consultants managing multiple client accounts
- Contractors with multiple work engagements
- Professionals with separate work/personal accounts
- Anyone in multi-tenant scenarios

## Documentation Structure

Comprehensive docs in `/docs` folder:
- Architecture, MCP Tools
- Authentication, Providers, Security
- Configuration, Onboarding, Telemetry

## Open Source Strategy

- **License**: MIT
- **Value**: No existing solution handles multi-tenant M365 + Google Workspace
- **Privacy**: Runs on your own machine or server
- **Community**: Designed for contributions and customization
