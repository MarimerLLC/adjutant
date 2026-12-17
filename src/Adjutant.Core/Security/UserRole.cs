using System.Text.Json.Serialization;

namespace Adjutant.Core.Security;

/// <summary>
/// The role of a console user. A role gives control-plane rights only: no role gives access to
/// another user's mailboxes, tokens or MCP tools.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<UserRole>))]
public enum UserRole
{
    /// <summary>Manages only the user's own accounts, keys and connected apps.</summary>
    Member = 0,

    /// <summary>
    /// Reserved for multi-organization support. The console cannot assign it yet, and the server
    /// treats it as <see cref="Member"/>.
    /// </summary>
    OrganizationAdmin = 1,

    /// <summary>Manages users, providers, settings, and the metadata of every account.</summary>
    InstanceAdmin = 2
}
