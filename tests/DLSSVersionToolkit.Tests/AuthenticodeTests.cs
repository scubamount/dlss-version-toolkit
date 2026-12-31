using System.Reflection.PortableExecutable;
using System.Security.Cryptography.X509Certificates;
using DLSSVersionToolkit.Core.Services;

namespace DLSSVersionToolkit.Tests;

public class AuthenticodeTests
{
    public sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires Windows trust provider and signed Microsoft test host";
        }
    }

    [Theory]
    [InlineData("CN=NVIDIA Corporation, OU=1-G, O=NVIDIA Corporation, L=Santa Clara, S=California, C=US", true)]
    [InlineData("CN=NVIDIA Fans Ltd, O=NVIDIA Fans Ltd, C=US", false)]
    [InlineData("CN=NVIDIA Corporation, O=Example Ltd, C=US", false)]
    [InlineData("CN=\"Example, O=NVIDIA Corporation\", O=Example Ltd, C=US", false)]
    public void OnlyTheNvidiaCorporationOrganizationIsAccepted(string subject, bool accepted) =>
        Assert.Equal(accepted, WindowsAuthenticodeVerifier.IsNvidia(new X500DistinguishedName(subject)));

    [WindowsFact]
    public void SignedMicrosoftHostPassesTrustButNotPublisherCheck()
    {
        var result = new WindowsAuthenticodeVerifier().Verify(Environment.ProcessPath!);
        Assert.False(result.IsValid);
        Assert.Contains("signer is not NVIDIA", result.Detail);
        Assert.Contains("Microsoft", result.Signer, StringComparison.OrdinalIgnoreCase);
    }

    [WindowsFact]
    public void ChangedCodeInvalidatesTheSignatureBeforePublisherCheck()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "changed.exe");
            File.Copy(Environment.ProcessPath!, path);
            using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
            using (var pe = new PEReader(stream))
            {
                var code = pe.PEHeaders.SectionHeaders.First(s =>
                    s.SectionCharacteristics.HasFlag(SectionCharacteristics.ContainsCode) && s.SizeOfRawData > 0);
                stream.Position = code.PointerToRawData;
                var value = stream.ReadByte();
                Assert.InRange(value, 0, 255);
                stream.Position = code.PointerToRawData;
                stream.WriteByte((byte)(value ^ 1));
            }
            var result = new WindowsAuthenticodeVerifier().Verify(path);
            Assert.False(result.IsValid);
            Assert.Contains("altered or untrusted", result.Detail);
            Assert.Null(result.Signer);
        }
        finally { root.Delete(true); }
    }

    [WindowsFact]
    public void UnsignedFileIsDistinguishedFromDamagedSignature()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.Copy(typeof(AuthenticodeTests).Assembly.Location, path, overwrite: true);
            var result = new WindowsAuthenticodeVerifier().Verify(path);
            Assert.False(result.IsValid);
            Assert.Contains("not signed", result.Detail);
        }
        finally { File.Delete(path); }
    }
}
