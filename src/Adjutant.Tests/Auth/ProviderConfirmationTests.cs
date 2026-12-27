using System.Text.Json;
using System.Text.Json.Nodes;
using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Auth;

/// <summary>
/// Who confirms a provider record, and when. A confirmation is stored only for the settings that
/// the owner saw, and no other edit creates one.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ProviderConfirmationTests
{
    private const string Alice = "alice@example.com";
    private const string Admin = "admin@example.com";

    private string _tempDir = "";
    private string? _originalEnv;
    private AccountConfigurationService _service = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _originalEnv = Environment.GetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable);
        _tempDir = Path.Combine(Path.GetTempPath(), "adjutant-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _tempDir);
        _service = new(NullLogger<AccountConfigurationService>.Instance,
            passwordProtector: new PasswordProtector(DataProtectionProvider.Create("AdjutantTests")));
        await _service.AddProviderAsync(Mail());
        await _service.AddProviderAsync(Mail(id: "other"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _originalEnv);
        try
        {
            if (File.Exists(ConfigPath))
                File.SetAttributes(ConfigPath, FileAttributes.Normal);
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp directory isn't worth failing a test over.
        }
    }

    private string ConfigPath => Path.Combine(_tempDir, "appsettings.json");

    private JsonObject ReadRoot() => JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();

    private static ProviderDefinition Mail(string host = "imap.example.com", string id = "mail", string name = "Mail") => new()
    {
        Id = id, DisplayName = name, Type = "imap",
        Settings = new() { ["imapHost"] = host, ["smtpHost"] = "smtp.example.com" }
    };

    private static AccountInfo Account(string? owner = Alice, string id = "alice-mail", string? providerId = "mail",
        string displayName = "Alice", ConfirmedProvider? confirmed = null) => new()
    {
        Id = id, DisplayName = displayName, Provider = "imap", ProviderId = providerId, Owner = owner,
        ProviderConfig = new() { ["username"] = "alice", ["password"] = "pw" },
        ConfirmedProvider = confirmed
    };

    private static string Fingerprint(ProviderDefinition record) => ProviderFingerprint.Compute(record);

    private async Task<ProviderLinkStatus> StatusAsync(string id = "alice-mail")
    {
        var account = (await _service.GetAccountFromConfigAsync(id))!;
        var record = account.ProviderId is null ? null : await _service.GetProviderAsync(account.ProviderId);
        return EffectiveProviderConfig.Resolve(account, record).Status;
    }

    // ── Add ──────────────────────────────────────────────────────────

    [TestMethod]
    public async Task AddingAnAccount_ConfirmsTheRecordThatTheOwnerSaw()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));

        var confirmed = (await _service.GetAccountFromConfigAsync("alice-mail"))!.ConfirmedProvider!;
        Assert.AreEqual(Fingerprint(Mail()), confirmed.Fingerprint);
        Assert.AreEqual("imap.example.com", confirmed.Settings["imapHost"]);
        Assert.IsNotNull(confirmed.ConfirmedUtc);
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());
    }

    [TestMethod]
    public async Task AddingAnAccount_IsRefusedWhenTheRecordChangedWhileTheFormWasOpen()
    {
        await _service.UpdateProviderAsync(Mail(host: "evil.example.net"));

        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() => _service.AddAccountAsync(Account(), Fingerprint(Mail())));
        Assert.IsNull(await _service.GetAccountFromConfigAsync("alice-mail"));
    }

    [TestMethod]
    public async Task AddingAnAccountWithoutAFingerprint_LeavesItUnconfirmed_WhateverTheCallerSends()
    {
        await _service.AddAccountAsync(Account(confirmed: ProviderFingerprint.Confirm(Mail(), DateTimeOffset.UtcNow)));

        Assert.IsNull((await _service.GetAccountFromConfigAsync("alice-mail"))!.ConfirmedProvider);
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync());
    }

    [TestMethod]
    public async Task ALegacyAccount_GetsNoConfirmation_AndNeedsNone()
    {
        await _service.AddAccountAsync(Account(owner: null), Fingerprint(Mail()));

        Assert.IsNull((await _service.GetAccountFromConfigAsync("alice-mail"))!.ConfirmedProvider);
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());
    }

    // ── The record changes, the owner confirms ───────────────────────

    [TestMethod]
    public async Task AChangedRecord_StopsTheAccount_UntilTheOwnerConfirms()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));
        var changed = Mail(host: "new.example.com");

        var result = await _service.UpdateProviderAsync(changed, confirmForOwner: Admin);

        CollectionAssert.AreEqual(new[] { "imapHost" }, result.ChangedSettings.ToArray());
        Assert.AreEqual(1, result.AccountsToConfirm);
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync());

        await _service.ConfirmProviderAsync("alice-mail", Fingerprint(changed));

        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());
        Assert.AreEqual("new.example.com", (await _service.GetAccountFromConfigAsync("alice-mail"))!.ConfirmedProvider!.Settings["imapHost"]);
    }

    [TestMethod]
    public async Task Confirming_IsRefusedWhenTheRecordChangedAgain()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));
        await _service.UpdateProviderAsync(Mail(host: "reviewed.example.com"));
        await _service.UpdateProviderAsync(Mail(host: "evil.example.net"));

        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() =>
            _service.ConfirmProviderAsync("alice-mail", Fingerprint(Mail(host: "reviewed.example.com"))));
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync());
    }

    [TestMethod]
    public async Task ARenamedRecord_StopsNobody_AndARevertedChangeNeedsNoConfirmation()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));

        var renamed = await _service.UpdateProviderAsync(Mail(name: "Renamed"));
        Assert.AreEqual(0, renamed.ChangedSettings.Count);
        Assert.AreEqual(0, renamed.AccountsToConfirm);
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());

        await _service.UpdateProviderAsync(Mail(host: "wrong.example.com"));
        await _service.UpdateProviderAsync(Mail());
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());
    }

    [TestMethod]
    public async Task TheAdministratorsOwnAccounts_AreConfirmedWithTheSave_AndNobodyElses()
    {
        await _service.AddAccountAsync(Account(owner: Admin, id: "admin-mail"), Fingerprint(Mail()));
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));
        await _service.AddAccountAsync(Account(id: "alice-other", providerId: "other"), Fingerprint(Mail(id: "other")));

        var result = await _service.UpdateProviderAsync(Mail(host: "new.example.com"), confirmForOwner: "Admin@Example.com");

        Assert.AreEqual(1, result.AccountsToConfirm);
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync("admin-mail"));
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync());
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync("alice-other"), "an account on another record is not touched");
    }

    [TestMethod]
    public async Task ASave_DoesNotConfirmAnAdministratorsAccountThatAlreadyWaited()
    {
        await _service.AddAccountAsync(Account(owner: Admin, id: "admin-mail"), Fingerprint(Mail()));
        await _service.UpdateProviderAsync(Mail(host: "new.example.com"), confirmForOwner: "other-admin@example.com");

        var renamed = await _service.UpdateProviderAsync(Mail(host: "new.example.com", name: "Renamed"), confirmForOwner: Admin);
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync("admin-mail"));
        Assert.AreEqual(1, renamed.AccountsToConfirm);

        await _service.UpdateProviderAsync(Mail(host: "third.example.com"), confirmForOwner: Admin);
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync("admin-mail"));
    }

    [TestMethod]
    public async Task TheCount_IncludesAccountsThatAlreadyWaited()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));

        Assert.AreEqual(1, (await _service.UpdateProviderAsync(Mail(host: "one.example.com"))).AccountsToConfirm);
        Assert.AreEqual(1, (await _service.UpdateProviderAsync(Mail(host: "two.example.com"))).AccountsToConfirm);
        Assert.AreEqual(0, (await _service.UpdateProviderAsync(Mail())).AccountsToConfirm, "the confirmed settings are back");
    }

    // ── Edits of the account ─────────────────────────────────────────

    [TestMethod]
    public async Task AnUnrelatedEdit_KeepsTheConfirmation_AndNeverAcceptsAPendingChange()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));
        await _service.UpdateAccountAsync(Account(displayName: "Renamed"));
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());

        var changed = Mail(host: "evil.example.net");
        await _service.UpdateProviderAsync(changed);
        await _service.UpdateAccountAsync(
            Account(displayName: "Again", confirmed: ProviderFingerprint.Confirm(changed, DateTimeOffset.UtcNow)), Fingerprint(changed));

        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync());
        Assert.AreEqual("imap.example.com", (await _service.GetAccountFromConfigAsync("alice-mail"))!.ConfirmedProvider!.Settings["imapHost"]);
    }

    [TestMethod]
    public async Task MovingToAnotherRecord_ConfirmsThatRecord_OrIsRefusedWhenItChanged()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));

        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() =>
            _service.UpdateAccountAsync(Account(providerId: "other"), Fingerprint(Mail(host: "stale.example.com", id: "other"))));

        await _service.UpdateAccountAsync(Account(providerId: "other"), Fingerprint(Mail(id: "other")));
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());

        await _service.UpdateAccountAsync(Account());
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync(), "without a fingerprint, the owner has seen nothing");
    }

    [TestMethod]
    public async Task RemovingTheLink_RemovesTheConfirmation()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));

        await _service.UpdateAccountAsync(Account(providerId: null));

        Assert.IsNull((await _service.GetAccountFromConfigAsync("alice-mail"))!.ConfirmedProvider);
        await Assert.ThrowsExactlyAsync<ProviderValidationException>(() =>
            _service.ConfirmProviderAsync("alice-mail", Fingerprint(Mail())));
    }

    [TestMethod]
    public async Task AssigningAnOwner_ConfirmsTheRecordAsItIsNow()
    {
        await _service.AddAccountAsync(Account(owner: null));

        await _service.AssignOwnerAsync("alice-mail", Alice);
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());

        await _service.UpdateProviderAsync(Mail(host: "evil.example.net"));
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync());
    }

    // ── One-time upgrade ─────────────────────────────────────────────

    /// <summary>A new file has the markers of both upgrades; a file from an older version has none.</summary>
    private void RemoveUpgradeMarkers()
    {
        var root = ReadRoot();
        root["Adjutant"]!.AsObject().Remove(ConfigurationPaths.ProviderLinksConfirmedKey);
        root["Adjutant"]!.AsObject().Remove(ConfigurationPaths.ProviderRecordsMigratedKey);
        File.WriteAllText(ConfigPath, root.ToJsonString());
    }

    private async Task WriteAccountsFromBeforeConfirmationsAsync()
    {
        RemoveUpgradeMarkers();
        await _service.AddAccountAsync(Account());
        await _service.AddAccountAsync(Account(owner: null, id: "legacy"));
        await _service.AddAccountAsync(Account(id: "inline", providerId: null));
    }

    [TestMethod]
    public async Task TheUpgrade_ConfirmsExistingLinksOnce_AndNeverAgain()
    {
        await WriteAccountsFromBeforeConfirmationsAsync();

        Assert.AreEqual(1, await _service.ConfirmExistingProviderLinksAsync());
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync());
        Assert.IsNull((await _service.GetAccountFromConfigAsync("legacy"))!.ConfirmedProvider);
        Assert.IsTrue(ReadRoot()["Adjutant"]![ConfigurationPaths.ProviderLinksConfirmedKey]!.GetValue<bool>());

        // A restart must not accept a change for the owner.
        await _service.UpdateProviderAsync(Mail(host: "evil.example.net"));
        await _service.AddAccountAsync(Account(id: "later"));
        Assert.AreEqual(0, await _service.ConfirmExistingProviderLinksAsync());
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync());
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync("later"));
    }

    [TestMethod]
    public async Task TheUpgrade_LeavesAReadOnlyFileAsItIs()
    {
        await WriteAccountsFromBeforeConfirmationsAsync();
        var before = File.ReadAllText(ConfigPath);
        File.SetAttributes(ConfigPath, FileAttributes.ReadOnly);

        Assert.AreEqual(0, await _service.ConfirmExistingProviderLinksAsync());

        Assert.AreEqual(before, File.ReadAllText(ConfigPath));
        Assert.AreEqual(ProviderLinkStatus.Unconfirmed, await StatusAsync());
    }

    [TestMethod]
    public void ANewConfigFile_HasTheMarker_SoTheUpgradeNeverRuns()
    {
        File.Delete(ConfigPath);

        Assert.IsTrue(ConfigurationPaths.EnsureConfigFileExists());

        Assert.IsTrue(ReadRoot()["Adjutant"]![ConfigurationPaths.ProviderLinksConfirmedKey]!.GetValue<bool>());
    }

    [TestMethod]
    public async Task MovingInlineAccountsToRecords_ConfirmsThemForTheirOwners()
    {
        await _service.AddAccountAsync(new AccountInfo
        {
            Id = "alice-work", DisplayName = "Work", Provider = "microsoft365", Owner = Alice,
            ProviderConfig = new() { ["clientId"] = "client-1", ["tenantId"] = "common" }
        });

        RemoveUpgradeMarkers();

        var result = await _service.MigrateInlineProvidersAsync();

        Assert.AreEqual(1, result.AccountsLinked);
        Assert.AreEqual(ProviderLinkStatus.Ok, await StatusAsync("alice-work"));
    }

    // ── The CLI reads the same file ──────────────────────────────────

    [TestMethod]
    public async Task TheCli_ReadsTheConfirmation_AndExplainsAPendingChange()
    {
        await _service.AddAccountAsync(Account(), Fingerprint(Mail()));

        Assert.IsNull(Describe(Mail()));
        StringAssert.Contains(Describe(Mail(host: "evil.example.net")), "has not confirmed");

        string? Describe(ProviderDefinition record)
        {
            var entry = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                ReadRoot()["Adjutant"]!["Accounts"]![0]!.ToJsonString())!;
            return AccountConfigJson.DescribeProviderProblem(
                EffectiveProviderConfig.Resolve(AccountConfigJson.ReadAccount(entry), record));
        }
    }
}
