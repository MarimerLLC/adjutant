using System.Net;
using System.Net.Sockets;
using System.Text;
using Adjutant.Core.Configuration;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.Tests.Helpers;
using MailKit.Net.Imap;
using MailKit.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Rocks;

namespace Adjutant.Tests.Providers;

/// <summary><see cref="ImapProviderService.WatchInboxAsync"/> with the real MailKit client against a scripted server.</summary>
[TestClass]
public class ImapIdleTests
{
    [TestMethod]
    public async Task NewMailDuringIdleCallsBack()
    {
        using var server = new IdleServer();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var calls = 0;

        var watching = CreateProvider(server).WatchInboxAsync("box", async () =>
        {
            if (++calls == 1)
                server.AnnounceOnNextIdle();
            else
                await stop.CancelAsync();
        }, stop.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(() => watching);
        Assert.AreEqual(2, calls);
        Assert.AreEqual(1, server.IdleCommands);
    }

    [TestMethod]
    public async Task IdleIsRenewedAndTheInboxCheckedAgain()
    {
        using var server = new IdleServer();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var provider = CreateProvider(server);
        provider.IdleRenewal = TimeSpan.FromMilliseconds(100);
        var calls = 0;

        var watching = provider.WatchInboxAsync("box", async () =>
        {
            if (++calls == 3)
                await stop.CancelAsync();
        }, stop.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(() => watching);
        Assert.AreEqual(2, server.IdleCommands);
        Assert.AreEqual(1, server.Connections, "The connection is kept.");
    }

    [TestMethod]
    public async Task AServerWithoutIdleReturnsWithoutACallback()
    {
        using var server = new IdleServer(supportsIdle: false);

        await CreateProvider(server).WatchInboxAsync("box", () => throw new AssertFailedException("Not watched."));

        Assert.AreEqual(0, server.IdleCommands);
    }

    [TestMethod]
    public async Task ADroppedConnectionThrows()
    {
        using var server = new IdleServer(dropOnIdle: true);

        var ex = await Assert.ThrowsAsync<Exception>(() =>
            CreateProvider(server).WatchInboxAsync("box", () => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(20)));

        Assert.IsTrue(ex is ImapProtocolException or IOException, ex.ToString());
    }

    [TestMethod]
    public async Task AServerThatStopsAnsweringThrows()
    {
        using var server = new IdleServer(silentAfterIdle: true);
        var provider = CreateProvider(server);
        provider.IdleRenewal = TimeSpan.FromMilliseconds(100);

        await Assert.ThrowsAsync<TimeoutException>(() => provider.WatchInboxAsync("box", () => Task.CompletedTask));
    }

    private static ImapProviderService CreateProvider(IdleServer server)
    {
        var registry = new IAccountRegistryCreateExpectations();
        registry.Setups.GetAccountAsync("box").ReturnValue(Task.FromResult<Core.Models.AccountInfo?>(
            TestData.CreateAccount(id: "box", provider: "imap", providerConfig: new() { ["username"] = "user", ["password"] = "pw" })));
        return new ImapProviderService(registry.Instance(), new PasswordProtector(new EphemeralDataProtectionProvider()),
            new TestOptionsMonitor<AdjutantConfiguration>(new AdjutantConfiguration()), NullLogger<ImapProviderService>.Instance)
        {
            OpenImap = (_, ct) => server.ConnectAsync(ct)
        };
    }

    /// <summary>A loopback IMAP server that knows just enough to log in, open the inbox and IDLE.</summary>
    private sealed class IdleServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _capabilities;
        private readonly bool _dropOnIdle;
        private readonly bool _silentAfterIdle;
        private volatile bool _announce;

        public IdleServer(bool supportsIdle = true, bool dropOnIdle = false, bool silentAfterIdle = false)
        {
            _capabilities = "IMAP4rev1" + (supportsIdle ? " IDLE" : "");
            _dropOnIdle = dropOnIdle;
            _silentAfterIdle = silentAfterIdle;
            _listener.Start();
            _ = ServeAsync();
        }

        public int IdleCommands { get; private set; }

        public int Connections { get; private set; }

        public void AnnounceOnNextIdle() => _announce = true;

        public async Task<ImapClient> ConnectAsync(CancellationToken ct)
        {
            var client = new ImapClient { Timeout = 1000 };
            await client.ConnectAsync("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, SecureSocketOptions.None, ct);
            await client.AuthenticateAsync("user", "pw", ct);
            return client;
        }

        public void Dispose() => _listener.Stop();

        private async Task ServeAsync()
        {
            using var tcp = await _listener.AcceptTcpClientAsync();
            Connections++;
            using var reader = new StreamReader(tcp.GetStream(), Encoding.Latin1);
            await using var writer = new StreamWriter(tcp.GetStream(), Encoding.Latin1) { NewLine = "\r\n", AutoFlush = true };

            await writer.WriteLineAsync($"* OK [CAPABILITY {_capabilities}] ready");
            while (await reader.ReadLineAsync() is { } line)
            {
                var parts = line.Split(' ');
                switch (parts[1])
                {
                    case "CAPABILITY":
                        await writer.WriteLineAsync($"* CAPABILITY {_capabilities}");
                        break;
                    case "LIST":
                        await writer.WriteLineAsync("* LIST () \"/\" \"INBOX\"");
                        break;
                    case "EXAMINE":
                        await writer.WriteLineAsync("* 1 EXISTS");
                        await writer.WriteLineAsync("* OK [UIDVALIDITY 1] valid");
                        break;
                    case "IDLE":
                        IdleCommands++;
                        if (_dropOnIdle)
                            return;
                        await writer.WriteLineAsync("+ idling");
                        if (_announce)
                            await writer.WriteLineAsync("* 2 EXISTS");
                        Assert.AreEqual("DONE", await reader.ReadLineAsync());
                        if (_silentAfterIdle)
                            await reader.ReadLineAsync();
                        break;
                }
                await writer.WriteLineAsync($"{parts[0]} OK done");
            }
        }
    }
}
