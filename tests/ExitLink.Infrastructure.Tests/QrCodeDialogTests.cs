using ExitLink.Web.Components.Pages.IpPool;
using Xunit;

namespace ExitLink.Infrastructure.Tests;

public sealed class QrCodeDialogTests
{
    [Fact]
    public void CreateImage_EmbedsPngAndChangesWithSelectedLink()
    {
        const string prefix = "data:image/png;base64,";
        var image = QrCodeDialog.CreateImage("socks://dXNlcjpwYXNz@192.0.2.7:5001#US-1");
        Assert.NotNull(image);
        Assert.StartsWith(prefix, image);
        var bytes = Convert.FromBase64String(image[prefix.Length..]);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
        Assert.NotEqual(image, QrCodeDialog.CreateImage("vmess://eyJ2IjoiMiJ9"));
    }

    [Fact]
    public void CreateImage_OversizedLinkFallsBackToCopy()
    {
        Assert.Null(QrCodeDialog.CreateImage("vless://" + new string('x', 4000)));
    }
}
