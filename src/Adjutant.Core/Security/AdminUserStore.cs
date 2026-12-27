using System.Text.Json;
using System.Text.Json.Serialization;
using Adjutant.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Adjutant.Core.Security;

/// <summary>Outcome of recording a sign-in.</summary>
public enum AdminSignInResult
{
    /// <summary>First time this address has signed in; its subject is now bound.</summary>
    FirstSignIn,

    /// <summary>Known address, and the provider subject matches what was bound.</summary>
    Recognized,

    /// <summary>
    /// Known address, but the provider's subject differs from the one bound on first sign-in.
    /// The address has been reassigned to a different person, or a second provider is asserting
    /// the same address. Either way the sign-in must be refused.
    /// </summary>
    SubjectMismatch,

    /// <summary>
    /// Known address, but the provider's authority differs from the one bound on first sign-in.
    /// A subject is unique only at one authority, so a different authority could assert the
    /// bound subject for another person. The sign-in must be refused.
    /// </summary>
    AuthorityMismatch
}

/// <summary>
/// Remembers the console users, in <c>{data}/admin-users.json</c>: who has signed in, and the
/// role and state of each address.
///
/// Its first security role is subject binding: the allow-list is by email, and an email address
/// is not a permanent identifier, so the first sign-in pins the provider's subject claim and
/// later sign-ins must present the same one. Its second is the role and the disable flag that
/// the console and the MCP endpoint read on every request.
/// </summary>
public sealed class AdminUserStore : IAdminUserStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ILogger<AdminUserStore> _logger;
    private readonly string _filePath;
    private readonly Lock _gate = new();

    /// <summary>The file version that has roles. Older files (no version) get <see cref="MigrateRoles"/>.</summary>
    public const int RolesVersion = 2;

    /// <summary>
    /// The file version in which every record was offered an authority. Files of
    /// <see cref="RolesVersion"/> get <see cref="BindAuthorities"/>.
    /// </summary>
    public const int AuthoritiesVersion = 3;

    private List<AdminUser> _users = [];
    private int _version;

    /// <param name="filePath">Overridable for tests; defaults to the shared data directory.</param>
    public AdminUserStore(ILogger<AdminUserStore> logger, string? filePath = null)
    {
        _logger = logger;
        _filePath = filePath ?? Path.Combine(ConfigurationPaths.GetDataDirectory(), "admin-users.json");
        Load();
    }

    public IReadOnlyList<AdminUser> List()
    {
        lock (_gate)
        {
            return _users.OrderBy(u => u.Email, StringComparer.Ordinal).ToList();
        }
    }

    public bool HasRecordedSignIn(IEnumerable<string> providers)
    {
        var schemes = providers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (schemes.Count == 0)
            return false;

        lock (_gate)
        {
            return _users.Any(u => u.HasSignedIn && schemes.Contains(u.Provider));
        }
    }

    public AdminUser? Find(string? email)
    {
        var normalized = AdminEmailAllowList.Normalize(email);
        if (normalized is null)
            return null;

        lock (_gate)
        {
            return _users.FirstOrDefault(u => u.Email == normalized);
        }
    }

    public AdminSignInResult RecordSignIn(string email, string provider, string? subject, string? authority = null, string? clientId = null)
    {
        var normalized = AdminEmailAllowList.Normalize(email)
            ?? throw new ArgumentException("An email address is required.", nameof(email));

        var now = DateTimeOffset.UtcNow;
        authority = NormalizeAuthority(authority);
        clientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId.Trim();

        lock (_gate)
        {
            var index = _users.FindIndex(u => u.Email == normalized);
            if (index < 0)
            {
                _users.Add(new AdminUser
                {
                    Email = normalized,
                    Provider = provider,
                    Subject = subject,
                    Authority = authority,
                    ClientId = clientId,
                    FirstSeenUtc = now,
                    LastSeenUtc = now
                });
                Save();
                // The email is personal data, so the log names only the provider.
                _logger.LogInformation("Admin console first sign-in of a new user via {Provider}", provider);
                return AdminSignInResult.FirstSignIn;
            }

            var existing = _users[index];

            // Only enforce when a subject was actually bound. Records written before subject
            // binding existed, or by a provider that omitted the claim, are adopted rather than
            // locked out — the next sign-in pins whatever subject is presented.
            if (!string.IsNullOrEmpty(existing.Subject) &&
                !string.IsNullOrEmpty(subject) &&
                !string.Equals(existing.Subject, subject, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Refused admin sign-in: {Provider} presented a subject that does not " +
                    "match the one bound at first sign-in.", provider);
                return AdminSignInResult.SubjectMismatch;
            }

            // The same rule for the authority: a record without one adopts the current authority.
            // BindAuthorities leaves only few of them: the provider was not configured at that
            // start, or someone removed the value on the host to let the user in again.
            if (existing.Authority is not null && authority is not null &&
                !string.Equals(NormalizeAuthority(existing.Authority), authority, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Refused admin sign-in: {Provider} now uses an authority that does not " +
                    "match the one bound at first sign-in.", provider);
                return AdminSignInResult.AuthorityMismatch;
            }

            // A record that an administrator wrote before the first sign-in (role or disable)
            // has no provider yet. This sign-in is its first one.
            var first = !existing.HasSignedIn;
            _users[index] = existing with
            {
                Provider = provider,
                Subject = existing.Subject ?? subject,
                Authority = existing.Authority ?? authority,
                // The subject matched, so it is valid for the client ID in use now.
                ClientId = clientId ?? existing.ClientId,
                FirstSeenUtc = first ? now : existing.FirstSeenUtc,
                LastSeenUtc = now
            };
            Save();
            return first ? AdminSignInResult.FirstSignIn : AdminSignInResult.Recognized;
        }
    }

    /// <summary>
    /// Makes an authority comparable: trims it, removes a trailing slash, and lower-cases the
    /// scheme and the host of an absolute URL. The path stays as it is (for example the tenant
    /// of Microsoft Entra). Returns null for an empty value.
    /// </summary>
    public static string? NormalizeAuthority(string? authority)
    {
        var trimmed = authority?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
            return null;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return trimmed;

        // Uri lower-cases the scheme and the host, and drops a default port.
        return (uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath).TrimEnd('/');
    }

    public bool Remove(string email)
    {
        var normalized = AdminEmailAllowList.Normalize(email);
        if (normalized is null)
            return false;

        lock (_gate)
        {
            var index = _users.FindIndex(u => u.Email == normalized);
            if (index < 0)
                return false;

            _users.RemoveAt(index);
            Save();
            _logger.LogInformation("Removed an admin console user record");
            return true;
        }
    }

    public UserRole GetRole(string? email) => Find(email)?.EffectiveRole ?? UserRole.Member;

    public bool IsEnabled(string? email) => Find(email)?.Enabled ?? true;

    public bool IsInstanceAdmin(string? email) =>
        Find(email) is { Enabled: true, EffectiveRole: UserRole.InstanceAdmin };

    public void SetRole(string email, UserRole role) =>
        Upsert(email, user => user with { Role = role });

    public void SetEnabled(string email, bool enabled) =>
        Upsert(email, user => user with { Enabled = enabled });

    public bool MigrateRoles(IEnumerable<string> allowedEntries)
    {
        var entries = allowedEntries
            .Select(AdminEmailAllowList.Normalize)
            .OfType<string>()
            .ToList();

        lock (_gate)
        {
            if (_version >= RolesVersion)
            {
                // A store from a build of this version without the roles file: write it now, so a
                // later downgrade cannot lose the roles.
                if (!File.Exists(RolesFilePath))
                    Save();
                return false;
            }

            // Every recorded user that the allow-list admits was an administrator before roles
            // existed, and so was every listed address that has not signed in yet.
            for (var i = 0; i < _users.Count; i++)
            {
                if (AdminEmailAllowList.IsAllowed(_users[i].Email, entries))
                    _users[i] = _users[i] with { Role = UserRole.InstanceAdmin };
            }

            foreach (var entry in entries.Where(e => !e.StartsWith('@')).Distinct(StringComparer.Ordinal))
            {
                if (_users.All(u => u.Email != entry))
                    _users.Add(new AdminUser { Email = entry, Role = UserRole.InstanceAdmin });
            }

            // Saved even when nothing changed: the version is what makes a later start skip this,
            // so that addresses added after the upgrade stay members.
            _version = RolesVersion;
            Save();
            _logger.LogInformation(
                "Upgraded the console user store to roles: {Count} user(s) are instance administrators",
                _users.Count(u => u.Role == UserRole.InstanceAdmin));
            return true;
        }
    }

    public bool BindAuthorities(Func<string, string?> currentAuthority)
    {
        lock (_gate)
        {
            if (_version >= AuthoritiesVersion)
                return false;

            // This writes the later version, which would make MigrateRoles skip its upgrade.
            if (_version < RolesVersion)
                throw new InvalidOperationException($"Call {nameof(MigrateRoles)} before {nameof(BindAuthorities)}.");

            var bound = 0;
            var unbound = 0;
            for (var i = 0; i < _users.Count; i++)
            {
                if (!_users[i].HasSignedIn || _users[i].Authority is not null)
                    continue;

                if (NormalizeAuthority(currentAuthority(_users[i].Provider)) is { } authority)
                {
                    _users[i] = _users[i] with { Authority = authority };
                    bound++;
                }
                else
                {
                    unbound++;
                }
            }

            // Saved even when nothing changed: the version is what makes a later start skip this,
            // so that a provider that is changed after the upgrade is not taken as the binding.
            _version = AuthoritiesVersion;
            Save();

            if (bound > 0)
            {
                _logger.LogInformation(
                    "Bound {Count} console user(s) from before the authority check to the current authority of their sign-in provider",
                    bound);
            }

            if (unbound > 0)
            {
                _logger.LogWarning(
                    "{Count} console user(s) have no bound authority, because their sign-in provider is not configured. " +
                    "Each one takes the authority of their next sign-in. See \"Authority binding\" in docs/security.md.",
                    unbound);
            }

            return true;
        }
    }

    public bool TryUpdate(string email, Func<AdminUser, AdminUser> change, Func<IReadOnlyList<AdminUser>, IReadOnlyList<AdminUser>, bool> accept)
    {
        var normalized = AdminEmailAllowList.Normalize(email)
            ?? throw new ArgumentException("An email address is required.", nameof(email));

        // The check and the write are under the same lock, so two changes at the same time
        // cannot both pass a check that only one of them may pass.
        lock (_gate)
        {
            var index = _users.FindIndex(u => u.Email == normalized);
            var changed = change(index < 0 ? new AdminUser { Email = normalized } : _users[index]);
            var after = _users.ToList();
            if (index < 0)
                after.Add(changed);
            else
                after[index] = changed;

            if (!accept(_users.ToList(), after))
                return false;

            _users = after;
            Save();
            return true;
        }
    }

    private void Upsert(string email, Func<AdminUser, AdminUser> change)
    {
        var normalized = AdminEmailAllowList.Normalize(email)
            ?? throw new ArgumentException("An email address is required.", nameof(email));

        lock (_gate)
        {
            var index = _users.FindIndex(u => u.Email == normalized);
            if (index < 0)
                _users.Add(change(new AdminUser { Email = normalized }));
            else
                _users[index] = change(_users[index]);
            Save();
        }
    }

    private void Load()
    {
        var loaded = File.Exists(_filePath);
        if (loaded)
        {
            try
            {
                var json = File.ReadAllText(_filePath);
                var document = JsonSerializer.Deserialize<UserFile>(json, JsonOptions);
                _users = document?.Users ?? [];
                _version = document?.Version ?? 0;
            }
            catch (Exception ex)
            {
                // Starting with an empty set would silently unbind every subject, turning a damaged
                // file into a downgrade of the console's identity checks.
                throw new InvalidOperationException(
                    $"Could not read the admin user store at '{_filePath}'. Fix or remove the file and restart " +
                    $"(roles and disabled users are restored from '{RolesFilePath}').", ex);
            }
        }

        RestoreRolesAfterDowngrade(loaded);
    }

    /// <summary>
    /// The file of roles next to the user store (<c>admin-users.roles.json</c>). Builds from
    /// before roles do not know it, so they leave it alone when they write the user store.
    /// </summary>
    public string RolesFilePath =>
        Path.Combine(Path.GetDirectoryName(_filePath) ?? "", Path.GetFileNameWithoutExtension(_filePath) + ".roles.json");

    /// <summary>
    /// A user store without the roles version, next to a roles file, was written by a build from
    /// before roles (after a downgrade) or replaced (removed because it was damaged). The roles
    /// and disables are restored from the roles file. Without this, <see cref="MigrateRoles"/>
    /// would run again and make every allow-listed address an instance administrator, members
    /// added since the upgrade included, and every disabled user would be enabled again.
    ///
    /// When an older build wrote the user store, a roles entry without a user is a user that the
    /// older build removed. That entry is not restored: an administrator who was removed must not
    /// come back as an administrator when the address is added again. The roles file is then
    /// written again from the users, so the entry goes away. When the user store is missing, every
    /// entry is restored, because there is no user list to compare with.
    /// </summary>
    /// <param name="userStoreLoaded">True when the user store file was there and was read.</param>
    private void RestoreRolesAfterDowngrade(bool userStoreLoaded)
    {
        if (_version >= RolesVersion || !File.Exists(RolesFilePath))
            return;

        RolesFile? roles;
        try
        {
            roles = JsonSerializer.Deserialize<RolesFile>(File.ReadAllText(RolesFilePath), JsonOptions);
        }
        catch (Exception ex)
        {
            // Ignoring it would let the upgrade run again and promote every listed address.
            throw new InvalidOperationException(
                $"Could not read the console roles at '{RolesFilePath}'. Fix the file and restart.", ex);
        }

        if (roles is null || roles.Version < RolesVersion)
            return;

        lock (_gate)
        {
            foreach (var entry in roles.Users)
            {
                var email = AdminEmailAllowList.Normalize(entry.Email);
                if (email is null)
                    continue;

                var index = _users.FindIndex(u => u.Email == email);
                if (index >= 0)
                    _users[index] = _users[index] with { Role = entry.Role, Enabled = entry.Enabled };
                else if (!userStoreLoaded)
                    _users.Add(new AdminUser { Email = email, Role = entry.Role, Enabled = entry.Enabled });
            }

            _version = RolesVersion;
            Save();
        }

        _logger.LogWarning(
            "The console user store was written by an older version of Adjutant or replaced. Restored the roles " +
            "and disabled users of {Count} user(s) from {RolesFile}.", roles.Users.Count, RolesFilePath);
    }

    /// <summary>Caller must hold <see cref="_gate"/>.</summary>
    private void Save()
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = _filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new UserFile { Version = _version, Users = _users }, JsonOptions));
        File.Move(temp, _filePath, overwrite: true);

        // The roles file is written only once roles exist. One from before the upgrade would make
        // the next start restore "everyone is a member" instead of running the upgrade.
        if (_version >= RolesVersion)
        {
            var rolesTemp = RolesFilePath + ".tmp";
            var roles = new RolesFile
            {
                Version = _version,
                Users = _users.Select(u => new RoleEntry { Email = u.Email, Role = u.Role, Enabled = u.Enabled }).ToList()
            };
            File.WriteAllText(rolesTemp, JsonSerializer.Serialize(roles, JsonOptions));
            File.Move(rolesTemp, RolesFilePath, overwrite: true);
        }
    }

    private sealed class UserFile
    {
        /// <summary>Absent (0) in files written before roles existed.</summary>
        public int Version { get; set; }

        public List<AdminUser> Users { get; set; } = [];
    }

    /// <summary>The roles file: the role and the disable flag of every user, and nothing else.</summary>
    private sealed class RolesFile
    {
        public int Version { get; set; }

        public List<RoleEntry> Users { get; set; } = [];
    }

    private sealed class RoleEntry
    {
        public string Email { get; set; } = "";

        public UserRole Role { get; set; } = UserRole.Member;

        public bool Enabled { get; set; } = true;
    }
}
