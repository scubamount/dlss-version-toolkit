namespace DLSSVersionToolkit.Core.Services;

using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

/// <summary>Result of an Authenticode signature check.</summary>
public class AuthenticodeResult
{
    public bool IsValid { get; set; }

    /// <summary>Why it failed, or the accepted signer subject.</summary>
    public string Detail { get; set; } = "";

    public string? Signer { get; set; }
}

/// <summary>
/// Authenticode verification for downloaded payloads. An interface so the OTA download path can
/// be tested on a non-Windows CI runner and so the reject arm can be armed with a bad signature
/// without needing a maliciously-signed fixture.
/// </summary>
public interface IAuthenticodeVerifier
{
    AuthenticodeResult Verify(string filePath);
}

/// <summary>
/// The real check. A payload is accepted only when it carries an Authenticode signature whose
/// chain builds and whose signer is NVIDIA.
///
/// The signer-name test is deliberately part of validity: a file can be perfectly signed and
/// still not be NVIDIA's, and "it had a signature" is not the question being asked when the
/// bytes came from an undocumented endpoint.
/// </summary>
public class WindowsAuthenticodeVerifier : IAuthenticodeVerifier
{
    private const string OrganizationOid = "2.5.4.10", AcceptedOrganization = "NVIDIA Corporation";

    /// <summary>
    /// True when the certificate's organization is NVIDIA Corporation. The certificate authority checks
    /// that field, and NVIDIA keeps it the same while the unit (OU) changes between releases.
    /// </summary>
    internal static bool IsNvidia(X500DistinguishedName subject) =>
        subject.EnumerateRelativeDistinguishedNames().Any(part =>
            !part.HasMultipleElements && part.GetSingleElementType().Value == OrganizationOid &&
            string.Equals(part.GetSingleElementValue(), AcceptedOrganization, StringComparison.OrdinalIgnoreCase));

    public AuthenticodeResult Verify(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            // The download path only runs on Windows. Reaching this on another OS means a test or
            // a port; fail closed rather than silently accepting unverified bytes.
            return new AuthenticodeResult
            {
                IsValid = false,
                Detail = "Authenticode verification is only available on Windows.",
            };
        }

        return VerifyOnWindows(filePath);
    }

    // WINTRUST_ACTION_GENERIC_VERIFY_V2 verifies the file digest and applies timestamp policy.
    private static readonly Guid VerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint NoUi = 2, FileChoice = 1, VerifyState = 1, CloseState = 2;
    private const uint RevokeWholeChain = 1, CheckChainExceptRoot = 0x80;
    private const int NoSignature = unchecked((int)0x800B0100);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Size;
        public IntPtr Path, Handle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallback, SipClient;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr State, UrlReference;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }

    // Prefixes of CRYPT_PROVIDER_SGNR and CRYPT_PROVIDER_CERT returned by WinTrust.
    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderSigner
    {
        public uint Size;
        public System.Runtime.InteropServices.ComTypes.FILETIME VerifyTime;
        public uint CertificateCount;
        public IntPtr Certificates;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public IntPtr Context;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, in Guid action, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, bool counterSigner, uint counterIndex);

    [SupportedOSPlatform("windows")]
    private static AuthenticodeResult VerifyOnWindows(string filePath)
    {
        var file = new FileInfo { Size = (uint)Marshal.SizeOf<FileInfo>() };
        var data = new TrustData
        {
            Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = NoUi, UnionChoice = FileChoice,
            StateAction = VerifyState, RevocationChecks = RevokeWholeChain, ProviderFlags = CheckChainExceptRoot
        };
        try
        {
            file.Path = Marshal.StringToCoTaskMemUni(Path.GetFullPath(filePath));
            data.File = Marshal.AllocHGlobal((int)file.Size);
            Marshal.StructureToPtr(file, data.File, false);
            var status = WinVerifyTrust(new IntPtr(-1), in VerifyV2, ref data);
            if (status == NoSignature)
                return new AuthenticodeResult { Detail = "File is not signed." };
            if (status != 0 || data.State == IntPtr.Zero)
                return new AuthenticodeResult { Detail = $"File is altered or untrusted (0x{status:X8})." };

            // Use the signer of the signature Windows actually verified, not a second file read.
            var provider = WTHelperProvDataFromStateData(data.State);
            var signerPtr = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            var signer = signerPtr == IntPtr.Zero ? default : Marshal.PtrToStructure<ProviderSigner>(signerPtr);
            if (signer.CertificateCount == 0 || signer.Certificates == IntPtr.Zero)
                return new AuthenticodeResult { Detail = "File is altered or untrusted: no verified signer." };
            var context = Marshal.PtrToStructure<ProviderCertificate>(signer.Certificates).Context;
            using var cert = new X509Certificate2(context);
            var trusted = IsNvidia(cert.SubjectName);
            return new AuthenticodeResult
            {
                IsValid = trusted,
                Signer = cert.Subject,
                Detail = trusted ? $"signed by {cert.Subject}" : $"signer is not NVIDIA ({cert.Subject})."
            };
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return new AuthenticodeResult { Detail = $"File is altered or untrusted: {ex.Message}" };
        }
        finally
        {
            if (data.State != IntPtr.Zero)
            {
                data.StateAction = CloseState;
                WinVerifyTrust(new IntPtr(-1), in VerifyV2, ref data);
            }
            Marshal.FreeHGlobal(data.File);
            Marshal.FreeCoTaskMem(file.Path);
        }
    }
}
