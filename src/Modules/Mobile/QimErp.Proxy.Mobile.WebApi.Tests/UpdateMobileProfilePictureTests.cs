using System.Text;
using System.Text.Json;
using FluentAssertions;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Profile;
using QimErp.Proxy.Mobile.WebApi.Services;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class UpdateMobileProfilePictureTests
{
    private static readonly byte[] ValidJpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] ValidPngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00];
    private static readonly byte[] ValidWebpBytes = [0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50];

    [Fact]
    public async Task Handle_resolves_employee_and_forwards_validated_jpeg_stream()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        var employeeId = Guid.NewGuid();
        currentUser.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid?)employeeId);
        people.Setup(x => x.UpdateProfilePictureAsync(
                employeeId,
                It.IsAny<Stream>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"e1"}""").RootElement));

        var handler = new UpdateMobileProfilePicture.Handler(people.Object, currentUser.Object);

        var result = await handler.Handle(
            new UpdateMobileProfilePicture.Command
            {
                FileName = "photo.jpg",
                ContentType = "image/jpeg",
                OpenRead = () => new MemoryStream(ValidJpegBytes),
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        people.Verify(
            x => x.UpdateProfilePictureAsync(
                employeeId,
                It.IsAny<Stream>(),
                "photo.jpg",
                "image/jpeg",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Handle_accepts_png_and_webp_and_uses_detected_content_type()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        var employeeId = Guid.NewGuid();
        currentUser.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid?)employeeId);
        people.Setup(x => x.UpdateProfilePictureAsync(
                employeeId,
                It.IsAny<Stream>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"e1"}""").RootElement));

        var handler = new UpdateMobileProfilePicture.Handler(people.Object, currentUser.Object);

        var pngResult = await handler.Handle(
            new UpdateMobileProfilePicture.Command
            {
                FileName = "avatar.exe",
                ContentType = "application/octet-stream",
                OpenRead = () => new MemoryStream(ValidPngBytes),
            },
            CancellationToken.None);

        var webpResult = await handler.Handle(
            new UpdateMobileProfilePicture.Command
            {
                FileName = "avatar.svg",
                ContentType = "application/octet-stream",
                OpenRead = () => new MemoryStream(ValidWebpBytes),
            },
            CancellationToken.None);

        pngResult.IsSuccess.Should().BeTrue();
        webpResult.IsSuccess.Should().BeTrue();
        people.Verify(x => x.UpdateProfilePictureAsync(employeeId, It.IsAny<Stream>(), "avatar.png", "image/png", It.IsAny<CancellationToken>()), Times.Once);
        people.Verify(x => x.UpdateProfilePictureAsync(employeeId, It.IsAny<Stream>(), "avatar.webp", "image/webp", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Handle_rejects_non_image_payload_with_400()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        var handler = new UpdateMobileProfilePicture.Handler(people.Object, currentUser.Object);

        var result = await handler.Handle(
            new UpdateMobileProfilePicture.Command
            {
                FileName = "evil.svg",
                ContentType = "image/jpeg",
                OpenRead = () => new MemoryStream(Encoding.UTF8.GetBytes("<svg onload=alert(1)/>")),
            },
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be("400");
        people.Verify(x => x.UpdateProfilePictureAsync(It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_rejects_oversized_file_with_413()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        var handler = new UpdateMobileProfilePicture.Handler(people.Object, currentUser.Object);
        var oversized = new byte[UpdateMobileProfilePicture.MaxProfilePictureBytes + 1];
        ValidJpegBytes.CopyTo(oversized, 0);

        var result = await handler.Handle(
            new UpdateMobileProfilePicture.Command
            {
                FileName = "huge.jpg",
                ContentType = "image/jpeg",
                OpenRead = () => new MemoryStream(oversized),
            },
            CancellationToken.None);

        result.IsFailure.Should().BeTrue();
        result.Code.Should().Be("413");
        people.Verify(x => x.UpdateProfilePictureAsync(It.IsAny<Guid>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_returns_error_when_employee_cannot_be_resolved()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var currentUser = new Mock<ICurrentEmployeeResolver>();
        currentUser.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid?)null);

        var handler = new UpdateMobileProfilePicture.Handler(people.Object, currentUser.Object);

        var result = await handler.Handle(
            new UpdateMobileProfilePicture.Command
            {
                FileName = "photo.jpg",
                ContentType = "image/jpeg",
                OpenRead = () => new MemoryStream(ValidJpegBytes),
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        people.Verify(
            x => x.UpdateProfilePictureAsync(
                It.IsAny<Guid>(),
                It.IsAny<Stream>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
