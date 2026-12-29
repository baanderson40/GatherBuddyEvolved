using System.Net;
using System.Net.Http;
using System.Text;
using GatherBuddy.Marketboard;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class UniversalisRetryTests
{
    private static readonly MarketCatalogItem Item = new(43, "Electrum Ingot", 10, false);
    private static readonly MarketTarget Gilgamesh = new("Gilgamesh", "Gilgamesh", "Aether", IsWorld: true);
    private const string Body = """{"itemID":43,"listings":[{"pricePerUnit":42,"quantity":99}]}""";

    private sealed class Handler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responses[Math.Min(Calls++, responses.Length - 1)]());
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent(Body, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Status(HttpStatusCode status, TimeSpan? retryAfter = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("") };
        if (retryAfter is { } delay) response.Headers.RetryAfter = new(delay);
        return response;
    }
    private static Func<HttpResponseMessage> Throws => () => throw new HttpRequestException("connection reset");

    private static (UniversalisService Service, Handler Handler, List<TimeSpan> Delays) Create(params Func<HttpResponseMessage>[] responses)
    {
        var handler = new Handler(responses);
        var delays = new List<TimeSpan>();
        var service = new UniversalisService(new HttpClient(handler))
        {
            Delay = (delay, _) => { delays.Add(delay); return Task.CompletedTask; },
        };
        return (service, handler, delays);
    }

    [Fact]
    public async Task NetworkFailureRetriesWithTwoThenFourSecondBackoff()
    {
        var (service, handler, delays) = Create(Throws, Throws, Ok);
        var data = await service.FetchAsync(Item, Gilgamesh, CancellationToken.None);
        Assert.Single(data.Listings);
        Assert.Equal(3, handler.Calls);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delays);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task TransientStatusRetries(HttpStatusCode status)
    {
        var (service, handler, _) = Create(() => Status(status), Ok);
        Assert.Single((await service.FetchAsync(Item, Gilgamesh, CancellationToken.None)).Listings);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task RetryAfterIsHonoredWithinBudget()
    {
        var (service, _, delays) = Create(() => Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(7)), Ok);
        await service.FetchAsync(Item, Gilgamesh, CancellationToken.None);
        Assert.Equal([TimeSpan.FromSeconds(7)], delays);
    }

    [Fact]
    public async Task RetryAfterBeyondBudgetFailsWithoutWaiting()
    {
        var (service, handler, delays) = Create(() => Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(60)), Ok);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => service.FetchAsync(Item, Gilgamesh, CancellationToken.None));
        Assert.Contains("rate limiting", error.Message);
        Assert.Equal(1, handler.Calls);
        Assert.Empty(delays);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task PermanentStatusFailsImmediately(HttpStatusCode status)
    {
        var (service, handler, _) = Create(() => Status(status), Ok);
        await Assert.ThrowsAsync<HttpRequestException>(() => service.FetchAsync(Item, Gilgamesh, CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task NotFoundIsNotRetried()
    {
        var (service, handler, _) = Create(() => Status(HttpStatusCode.NotFound), Ok);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.FetchAsync(Item, Gilgamesh, CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task GivesUpAfterThreeAttempts()
    {
        var (service, handler, _) = Create(() => Status(HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<HttpRequestException>(() => service.FetchAsync(Item, Gilgamesh, CancellationToken.None));
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task EmptyListingsAreASuccess()
    {
        var (service, handler, _) = Create(() => new(HttpStatusCode.OK) { Content = new StringContent("""{"itemID":43,"listings":[]}""") });
        Assert.Empty((await service.FetchAsync(Item, Gilgamesh, CancellationToken.None)).Listings);
        Assert.Equal(1, handler.Calls);
    }
}
