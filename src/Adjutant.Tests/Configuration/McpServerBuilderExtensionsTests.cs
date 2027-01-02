using System.IO.Pipelines;
using System.Reflection;
using Adjutant.Core.Configuration;
using Adjutant.Core.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Adjutant.Tests.Configuration;

[TestClass]
public class McpServerBuilderExtensionsTests
{
    [TestMethod]
    public void WithAdjutantTools_RegistersEveryToolOfCore()
    {
        var expected = typeof(ListAccountsTool).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(t => t.GetMethods())
            .Count(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null);

        var services = new ServiceCollection();
        services.AddMcpServer().WithAdjutantTools();
        using var provider = services.BuildServiceProvider();

        Assert.AreEqual(expected, provider.GetServices<McpServerTool>().Count());
    }

    [TestMethod]
    public async Task CallWithoutARequiredParameter_NamesTheParameter()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        // The same registrations as the stdio server.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAdjutantCore();
        services.AddMcpServer()
            .WithStreamServerTransport(clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream())
            .WithAdjutantTools();
        await using var provider = services.BuildServiceProvider();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var serverTask = provider.GetRequiredService<McpServer>().RunAsync(cts.Token);

        await using var client = await McpClient.CreateAsync(
            new StreamClientTransport(clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream()),
            cancellationToken: cts.Token);
        var result = await client.CallToolAsync(
            "delete_email", new Dictionary<string, object?> { ["accountId"] = "mail" }, cancellationToken: cts.Token);
        await cts.CancelAsync();
        try { await serverTask; } catch (OperationCanceledException) { }

        Assert.IsTrue(result.IsError);
        StringAssert.Contains(
            string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)),
            "Required parameter 'emailId' was not provided to 'delete_email'.");
    }
}
