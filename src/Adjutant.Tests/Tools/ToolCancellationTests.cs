using System.Reflection;
using Adjutant.Core.Models;
using Adjutant.Core.Services;
using Adjutant.Core.Tools;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Rocks;

namespace Adjutant.Tests.Tools;

[TestClass]
public class ToolCancellationTests
{
    [TestMethod]
    public void EveryToolThatCallsAProvider_TakesACancellationToken()
    {
        var missing = typeof(GetEmailsTool).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods())
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .Where(m => m.GetParameters().All(p => p.ParameterType != typeof(CancellationToken)))
            .Select(m => m.Name)
            .Order()
            .ToArray();

        // These two only read what the server already has.
        CollectionAssert.AreEqual(new[] { "GetGuide", "ListAccounts" }, missing);
    }

    [TestMethod]
    public async Task GetEmails_PassesTheCallersToken()
    {
        using var cts = new CancellationTokenSource();
        CancellationToken seen = default;
        var provider = new IProviderServiceCreateExpectations();
        provider.Setups.GetEmailsAsync("acc-1", Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<bool>(),
                Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Callback((_, _, _, _, _, _, token) =>
            {
                seen = token;
                return Task.FromResult(Enumerable.Empty<EmailMessage>());
            });
        var (registry, factory) = Services(provider);
        var tool = new GetEmailsTool(registry, factory, NullLogger<GetEmailsTool>.Instance);

        await tool.GetEmails("acc-1", cancellationToken: cts.Token);

        Assert.AreEqual(cts.Token, seen);
    }

    [TestMethod]
    [DataRow(10)]
    [DataRow(15)]
    public async Task BulkDelete_AStuckBatch_DoesNotHoldUpAnother_AndCanBeCancelled(int size)
    {
        using var cts = new CancellationTokenSource();
        var provider = new IProviderServiceCreateExpectations();
        provider.Setups.DeleteEmailAsync("acc-1", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Callback((_, id, token) => id.StartsWith("stuck") ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask)
            .ExpectedCallCount(11);
        var (registry, factory) = Services(provider, calls: 11, lookups: 2);
        var tool = new BulkDeleteEmailsTool(registry, factory, NullLogger<BulkDeleteEmailsTool>.Instance);

        // Ten items fill every slot of the first batch; any more wait for one.
        var stuck = tool.BulkDeleteEmails(Items("stuck", size), cts.Token);
        await tool.BulkDeleteEmails(Items("ok", 1)).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsFalse(stuck.IsCompleted);

        await cts.CancelAsync();
        await Assert.ThrowsAsync<Exception>(() => stuck.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private static BulkEmailItem[] Items(string prefix, int count) =>
        Enumerable.Range(0, count).Select(i => new BulkEmailItem { AccountId = "acc-1", EmailId = $"{prefix}-{i}" }).ToArray();

    private static (IAccountRegistry, IProviderServiceFactory) Services(
        IProviderServiceCreateExpectations provider, uint calls = 1, uint lookups = 1)
    {
        var registry = new IAccountRegistryCreateExpectations();
        registry.Setups.GetAccountAsync("acc-1")
            .ReturnValue(Task.FromResult<AccountInfo?>(TestData.CreateAccount(id: "acc-1", provider: "microsoft365")))
            .ExpectedCallCount(lookups);
        var factory = new IProviderServiceFactoryCreateExpectations();
        factory.Setups.GetProvider("microsoft365").ReturnValue(provider.Instance()).ExpectedCallCount(calls);
        return (registry.Instance(), factory.Instance());
    }
}
