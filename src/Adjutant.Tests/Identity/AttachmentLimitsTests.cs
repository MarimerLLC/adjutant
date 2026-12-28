using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.HttpServer.Endpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Adjutant.Tests.Identity;

/// <summary>The attachment store limits an operator sets in Adjutant:Attachments (#170).</summary>
[TestClass]
[DoNotParallelize]
public class AttachmentLimitsTests
{
    private const int Megabyte = 1024 * 1024;

    [TestMethod]
    public async Task Without_settings_the_limits_keep_their_defaults()
    {
        await using var app = new AdjutantApp();

        var limits = app.Services.GetRequiredService<IOptions<AttachmentStoreOptions>>().Value;

        Assert.AreEqual(10 * Megabyte, limits.MaxBytesPerAttachment);
        Assert.AreEqual(50L * Megabyte, limits.MaxBytesPerOwner);
        Assert.AreEqual(100L * Megabyte, limits.MaxTotalBytes);
        Assert.AreEqual(TimeSpan.FromMinutes(15), limits.Ttl);
    }

    [TestMethod]
    public async Task An_environment_variable_sets_the_limit_and_the_upload_error_reports_it()
    {
        using var limit = new EnvironmentSetting("MaxBytesPerAttachment", "1500");
        await using var app = new AdjutantApp();
        using var client = Authorized(app, app.CreateClient());

        using var accepted = await UploadAsync(client, 1500);
        using var refused = await UploadAsync(client, 1501);

        Assert.AreEqual(HttpStatusCode.Created, accepted.StatusCode);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), $"{1500:N0} bytes or less");
    }

    [TestMethod]
    public async Task A_limit_above_the_web_servers_default_body_size_applies_to_uploads()
    {
        using var limit = new EnvironmentSetting("MaxBytesPerAttachment", (32 * Megabyte).ToString());
        await using var app = new AdjutantApp();
        // The in-memory test server has no body limit, so this needs the real one.
        app.UseKestrel(0);
        app.StartServer();
        using var client = Authorized(app, app.CreateClient());

        using var response = await UploadAsync(client, 32 * Megabyte);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        var stored = await response.Content.ReadFromJsonAsync<AttachmentEndpoints.UploadResponse>();
        Assert.AreEqual(32L * Megabyte, stored!.Size);
    }

    [TestMethod]
    [DataRow("MaxBytesPerAttachment", "0")]
    [DataRow("MaxBytesPerAttachment", "62914560", DisplayName = "One file over the default 50 MB per user")]
    [DataRow("MaxTotalBytes", "1048576", DisplayName = "Total under the default 10 MB per file")]
    [DataRow("Ttl", "00:00:00")]
    public async Task The_server_does_not_start_with_limits_that_cannot_work(string name, string value)
    {
        using var limit = new EnvironmentSetting(name, value);
        await using var app = new AdjutantApp();

        var error = Assert.ThrowsExactly<OptionsValidationException>(() => app.CreateClient());

        StringAssert.Contains(error.Message, AttachmentStoreOptions.SectionName);
    }

    private static HttpClient Authorized(AdjutantApp app, HttpClient client)
    {
        var (_, key) = app.Services.GetRequiredService<IMcpKeyStore>().Create("test");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, int size)
    {
        using var body = new MultipartFormDataContent { { new ByteArrayContent(new byte[size]), "file", "test.bin" } };
        return await client.PostAsync("/attachments", body);
    }

    /// <summary>Sets one attachment limit the way an operator does, until disposed.</summary>
    private sealed class EnvironmentSetting : IDisposable
    {
        private readonly string _variable;

        public EnvironmentSetting(string name, string value)
        {
            _variable = "ADJUTANT_Adjutant__Attachments__" + name;
            Environment.SetEnvironmentVariable(_variable, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_variable, null);
    }
}
