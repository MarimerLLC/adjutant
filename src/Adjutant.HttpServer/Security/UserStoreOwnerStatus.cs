using Adjutant.Core.Security;

namespace Adjutant.HttpServer.Security;

/// <summary>The owner of an account is enabled unless an administrator disabled the user.</summary>
internal sealed class UserStoreOwnerStatus(IAdminUserStore users) : IAccountOwnerStatus
{
    public bool IsOwnerEnabled(string owner, string organizationId) => users.IsEnabled(owner);
}
