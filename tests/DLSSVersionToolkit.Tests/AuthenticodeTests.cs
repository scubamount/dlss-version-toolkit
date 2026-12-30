using System.Reflection.PortableExecutable;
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
