using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.People;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class MobilePeopleDirectoryTests
{
    [Fact]
    public async Task Directory_forwards_search_body()
    {
        object? captured = null;
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetDirectoryAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((b, _) => captured = b)
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[],"totalCount":0}""").RootElement));

        var handler = new GetMobilePeopleDirectory.Handler(people.Object);

        var result = await handler.Handle(
            new GetMobilePeopleDirectory.Command
            {
                Body = JsonDocument.Parse(
                    """{"pageNumber":1,"pageSize":50,"searchTerm":"ada","filter":"all-employees"}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        JsonSerializer.Serialize(captured).Should().Contain("\"ada\"").And.Contain("\"pageSize\":50");
        people.Verify(x => x.GetDirectoryAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(500, 100)]
    [InlineData(0, 1)]
    [InlineData(-10, 1)]
    [InlineData(25, 25)]
    public async Task Directory_clamps_page_size_to_1_through_100(int requestedPageSize, int expectedPageSize)
    {
        object? captured = null;
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetDirectoryAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((b, _) => captured = b)
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[],"totalCount":0}""").RootElement));

        var handler = new GetMobilePeopleDirectory.Handler(people.Object);

        var result = await handler.Handle(
            new GetMobilePeopleDirectory.Command
            {
                Body = JsonDocument.Parse($$"""{"pageNumber":1,"pageSize":{{requestedPageSize}}}""").RootElement
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(captured));
        doc.RootElement.GetProperty("pageSize").GetInt32().Should().Be(expectedPageSize);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""[]""")]
    [InlineData("""{"workDetailsOnly":false}""")]
    [InlineData("""{"WorkDetailsOnly":false}""")]
    public async Task Directory_always_asks_for_work_details_only(string body)
    {
        object? captured = null;
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetDirectoryAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((b, _) => captured = b)
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[],"totalCount":0}""").RootElement));

        await new GetMobilePeopleDirectory.Handler(people.Object).Handle(
            new GetMobilePeopleDirectory.Command { Body = JsonDocument.Parse(body).RootElement }, CancellationToken.None);

        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(captured));
        doc.RootElement.EnumerateObject()
            .Where(x => x.Name.Equals("workDetailsOnly", StringComparison.OrdinalIgnoreCase))
            .Should().ContainSingle().Which.Value.GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Directory_empty_body_does_not_throw_json_exception()
    {
        var emptyStreamContext = new DefaultHttpContext();
        emptyStreamContext.Request.Body = new MemoryStream(Array.Empty<byte>());

        var body = await GetMobilePeopleDirectory.ReadBodyOrEmptyObjectAsync(
            emptyStreamContext.Request,
            CancellationToken.None);

        body.ValueKind.Should().Be(JsonValueKind.Object);

        object? captured = null;
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetDirectoryAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Callback<object, CancellationToken>((b, _) => captured = b)
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"items":[],"totalCount":0}""").RootElement));

        var handler = new GetMobilePeopleDirectory.Handler(people.Object);
        var result = await handler.Handle(new GetMobilePeopleDirectory.Command { Body = body }, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(captured));
        doc.RootElement.GetProperty("pageNumber").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("pageSize").GetInt32().Should().Be(100);
    }

    [Fact]
    public async Task Filters_delegates()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetFiltersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"filters":[]}""").RootElement));

        var handler = new GetMobilePeopleFilters.Handler(people.Object);

        var result = await handler.Handle(new GetMobilePeopleFilters.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        people.Verify(x => x.GetFiltersAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
