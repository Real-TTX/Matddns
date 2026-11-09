using System.Net;
using MatPlatform;
using Microsoft.AspNetCore.Hosting;

namespace Matddns.Tests;

/// <summary>Matddns with MAT_FRAME_ANCESTORS, as Mattiverse sets it (MatDesign docs/PLATFORM.md "Shown inside another app").</summary>
public sealed class FramedMatddnsFactory : MatddnsFactory
{
    public const string Mattiverse = "http://localhost:8030";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting(MatFrameAncestors.Variable, Mattiverse);
    }
}

/// <summary>Mattiverse may show Matddns in its window: the origins of MAT_FRAME_ANCESTORS replace the DENY, the other headers stay.</summary>
public sealed class FrameAncestorsTests : IDisposable
{
    private readonly FramedMatddnsFactory _site = new();

    public void Dispose() => _site.Dispose();

    [Theory]
    [InlineData("/Login")]
    [InlineData("/api/health")]
    [InlineData("/")]
    public async Task Mattiverse_may_frame_every_answer(string path)
    {
        var response = await _site.Browser().GetAsync(path);

        Assert.False(response.Headers.Contains("X-Frame-Options"));
        Assert.Equal("frame-ancestors 'self' http://localhost:8030", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    public async Task Without_it_nobody_may()
    {
        using var plain = new MatddnsFactory();
        var response = await plain.Browser().GetAsync("/Login");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }
}
