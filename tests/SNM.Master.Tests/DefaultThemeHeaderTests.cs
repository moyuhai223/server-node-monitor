using System.Net;

namespace SNM.Master.Tests;

public sealed class DefaultThemeHeaderTests(MasterFactory factory) : IClassFixture<MasterFactory>
{
    [Theory]
    [InlineData("/")]
    [InlineData("/themes/default/")]
    [InlineData("/themes/default/index.html")]
    public async Task FramingPolicyAlsoAppliesToHeadAndRevalidation(string path)
    {
        using var client = factory.CreateClient();
        using var page = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("default", page.Headers.GetValues("X-SNM-Theme").Single());
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        using var recheck = new HttpRequestMessage(HttpMethod.Get, path);
        recheck.Headers.IfNoneMatch.Add(page.Headers.ETag!);
        using var cached = await client.SendAsync(recheck);
        Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
        foreach (var response in new[] { page, head, cached })
        {
            Assert.Equal("SAMEORIGIN", response.Headers.GetValues("X-Frame-Options").Single());
            Assert.Contains("frame-ancestors 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Contains("camera=()", response.Headers.GetValues("Permissions-Policy").Single());
            Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        }
    }

    [Fact]
    public async Task OtherThemesAndStaticAssetsDoNotInheritDefaultDocumentPolicy()
    {
        using var client = factory.CreateClient();
        foreach (var path in new[] { "/themes/minimal/", "/themes/default/theme.js" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("Permissions-Policy"));
        }
    }
}
