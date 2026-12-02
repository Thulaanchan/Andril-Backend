using System.Security.Cryptography;
using Andril.Hobbies.Map.Contributions;
using Xunit;

namespace Andril.UnitTests.Hobbies;

public sealed class WorkstreamCMapProvenanceTests
{
    [Fact]
    public async Task VerifiedMapCameraProvenance_RequiresMatchingStatementSha256AndAttestationFlags()
    {
        var scope = new MapMediaScope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var mediaId = Guid.NewGuid();
        var challenge = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var reservation = new MapMediaReservation(scope, mediaId, challenge, now.AddMinutes(-1), now.AddMinutes(5));
        var sha = Convert.ToHexString(SHA256.HashData("jpeg-bytes"u8));
        var media = new VerifiedMapMedia(mediaId, "map/a.jpg", "\"v1\"", sha);

        var provenance = new VerifiedMapCameraProvenance(new StubCaptureVerifier(new MapCaptureStatement(
            scope, mediaId, challenge, "\"v1\"", sha, now, true, true, true)));
        var verified = await provenance.VerifyCaptureAsync(reservation, media, CancellationToken.None);
        Assert.Equal(now, verified);

        var mismatchProvenance = new VerifiedMapCameraProvenance(new StubCaptureVerifier(new MapCaptureStatement(
            scope, mediaId, challenge, "\"v1\"", "0000", now, true, true, true)));
        Assert.Null(await mismatchProvenance.VerifyCaptureAsync(reservation, media, CancellationToken.None));

        var unattestedProvenance = new VerifiedMapCameraProvenance(new StubCaptureVerifier(new MapCaptureStatement(
            scope, mediaId, challenge, "\"v1\"", sha, now, true, false, true)));
        Assert.Null(await unattestedProvenance.VerifyCaptureAsync(reservation, media, CancellationToken.None));
    }

    private sealed class StubCaptureVerifier(MapCaptureStatement statement) : IMapCaptureStatementVerifier
    {
        public Task<MapCaptureStatement?> FindVerifiedAsync(
            MapMediaScope scope, Guid mediaId, Guid challenge, CancellationToken cancellationToken) =>
            Task.FromResult<MapCaptureStatement?>(statement);
    }
}
