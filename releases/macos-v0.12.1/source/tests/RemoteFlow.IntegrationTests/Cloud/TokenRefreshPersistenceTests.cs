using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RemoteFlow.Core.Cloud;
using RemoteFlow.Infrastructure.Sync;
using Xunit;

namespace RemoteFlow.IntegrationTests.Cloud;

/// <summary>刷新访问令牌时，只有刷新令牌真的轮换了才重写保险库。</summary>
public sealed class TokenRefreshPersistenceTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 3)]
    public async Task 刷新令牌未轮换时不重写_轮换时每次都保存(bool rotate, int expectedWrites)
    {
        var store = new CountingTokenStore(new CloudSession("rt-0", Guid.NewGuid(), "app", "device"));
        var handler = new FakeCloud(rotate);
        var client = new AppsCloudClient(
            new HttpClient(handler), new CloudEndpoint { BaseUrl = "https://cloud.test/" }, store,
            NullLogger<AppsCloudClient>.Instance);

        // 访问令牌有效期只有 10 秒（低于 30 秒的提前量），每次调用都会触发一次刷新。
        for (var i = 0; i < 3; i++)
        {
            await client.SetRequireApprovalAsync(true);
        }

        Assert.Equal(3, handler.Refreshes);
        Assert.Equal(expectedWrites, store.Writes);
        Assert.Equal(rotate ? "rt-3" : "rt-0", (await store.GetAsync())!.RefreshToken);
    }

    private sealed class CountingTokenStore(CloudSession initial) : ICloudTokenStore
    {
        private CloudSession? _session = initial;

        public int Writes { get; private set; }

        public Task<CloudSession?> GetAsync(CancellationToken ct = default) => Task.FromResult(_session);

        public Task SetAsync(CloudSession session, CancellationToken ct = default)
        {
            Writes++;
            _session = session;
            return Task.CompletedTask;
        }

        public Task ClearAsync(CancellationToken ct = default)
        {
            _session = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCloud(bool rotate) : HttpMessageHandler
    {
        public int Refreshes { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/auth/refresh", StringComparison.Ordinal))
            {
                Refreshes++;
                var refresh = rotate ? $"rt-{Refreshes}" : "rt-0";
                var expires = DateTimeOffset.UtcNow.AddSeconds(10).ToString("O");
                var json = $$"""{"accessToken":"at-{{Refreshes}}","refreshToken":"{{refresh}}","expiresAt":"{{expires}}"}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }
}
