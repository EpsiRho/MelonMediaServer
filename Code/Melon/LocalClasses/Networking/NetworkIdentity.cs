using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Crypto.Parameters;
using Serilog;

namespace Melon.LocalClasses.Networking;

/// <summary>
/// Who this server is to its clients: a stable id, the self-signed HTTPS certificate clients pin by fingerprint, and the
/// Ed25519 key its Pkarr records are published under. All three are made once and kept in Configs.
/// <para>
/// Certificates are ECDSA P-384. One made before that (P-256) isn't dropped at once, since every app has it pinned: Melon
/// makes the P-384 one alongside it and keeps serving the old one for <see cref="UpgradeNotice"/>. Meanwhile apps that connect
/// learn the next fingerprint over their pinned connection (<see cref="NextFingerprint"/>) and pin both, so the switch goes
/// unnoticed. Apps that stay away the whole time ask their user to confirm the new fingerprint, as when pairing.
/// </para>
/// </summary>
public static class NetworkIdentity
{
    private sealed class IdentityFile
    {
        public string? ServerId { get; set; }
        /// <summary>Base64 PFX of the certificate (protected).</summary>
        public string? Certificate { get; set; }
        /// <summary>Base64 Ed25519 seed (protected).</summary>
        public string? PkarrSeed { get; set; }
        /// <summary>Base64 PFX of the certificate that replaces <see cref="Certificate"/> (protected), while apps learn it.</summary>
        public string? NextCertificate { get; set; }
        /// <summary>When <see cref="NextCertificate"/> starts being served.</summary>
        public DateTime? NextCertificateFromUtc { get; set; }
    }

    /// <summary>How long a replacement certificate is announced before Melon starts serving it.</summary>
    public static readonly TimeSpan UpgradeNotice = TimeSpan.FromDays(30);

    private static readonly string[] Protected = ["Certificate", "PkarrSeed", "NextCertificate"];

    /// <summary>The certificate Melon serves changed (an upgrade took effect). Raised outside any lock.</summary>
    public static event Action? CertificateChanged;

    private static readonly object Gate = new();
    private static IdentityFile? file;
    private static X509Certificate2? certificate, nextCertificate;

    private static IdentityFile Load()
    {
        if (file != null) return file;
        try { file = Storage.LoadConfigFile<IdentityFile>("NetworkIdentity", Protected, out _); }
        catch (Exception ex) { Log.Warning("Network identity unreadable ({ErrorType}); creating a new one. Devices will need to scan a new QR code.", ex.GetType().Name); }
        file ??= new IdentityFile();
        bool changed = false;
        if (string.IsNullOrEmpty(file.ServerId)) { file.ServerId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant(); changed = true; }
        if (string.IsNullOrEmpty(file.PkarrSeed)) { file.PkarrSeed = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); changed = true; }
        if (changed) Save();
        return file;
    }

    private static void Save()
    {
        var copy = new IdentityFile { ServerId = file!.ServerId, Certificate = file.Certificate, PkarrSeed = file.PkarrSeed,
            NextCertificate = file.NextCertificate, NextCertificateFromUtc = file.NextCertificateFromUtc };
        try { Storage.SaveConfigFile("NetworkIdentity", copy, Protected); }
        catch (Exception ex) { Log.Warning("Network identity couldn't be saved ({ErrorType}).", ex.GetType().Name); }
    }

    /// <summary>16 hex characters, the same for the life of this Melon install.</summary>
    public static string ServerId { get { lock (Gate) return Load().ServerId!; } }

    /// <summary>
    /// The certificate Automatic networking serves on the HTTPS port, read on every TLS handshake. Made on first use; valid for
    /// 20 years. A scheduled upgrade takes effect here once its date has passed.
    /// </summary>
    public static X509Certificate2 Certificate
    {
        get
        {
            bool changed;
            X509Certificate2 current;
            lock (Gate) current = CurrentLocked(out changed);
            if (changed) CertificateChanged?.Invoke();
            return current;
        }
    }

    private static X509Certificate2 CurrentLocked(out bool changed)
    {
        changed = false;
        var f = Load();
        if (f.NextCertificateFromUtc is { } from && DateTime.UtcNow >= from) changed = PromoteLocked("its date came");
        if (certificate != null) return certificate;
        if (!string.IsNullOrEmpty(f.Certificate))
        {
            try { certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(f.Certificate), null, X509KeyStorageFlags.Exportable); }
            catch (Exception ex) { Log.Warning("Saved HTTPS certificate unreadable ({ErrorType}); making a new one.", ex.GetType().Name); certificate = null; }
        }
        if (certificate == null || !certificate.HasPrivateKey)
        {
            certificate = Create(f.ServerId!);
            f.Certificate = Convert.ToBase64String(certificate.Export(X509ContentType.Pkcs12));
            // Apps have to pair again anyway, so a pending upgrade has nothing left to do.
            f.NextCertificate = null; f.NextCertificateFromUtc = null; nextCertificate = null;
            Save();
            Log.Information("Made a new HTTPS certificate, fingerprint {Fingerprint}", Fingerprint(certificate));
        }
        else if (!IsCurrentStrength(certificate) && NextLocked() == null)
        {
            nextCertificate = Create(f.ServerId!);
            f.NextCertificate = Convert.ToBase64String(nextCertificate.Export(X509ContentType.Pkcs12));
            f.NextCertificateFromUtc = DateTime.UtcNow + UpgradeNotice;
            Save();
            Log.Information("Made a P-384 HTTPS certificate to replace the current one on {Date:u}. Apps learn its fingerprint {Fingerprint} until then.",
                f.NextCertificateFromUtc, Fingerprint(nextCertificate));
        }
        return certificate;
    }

    private static X509Certificate2? NextLocked()
    {
        if (nextCertificate != null) return nextCertificate;
        var f = Load();
        if (string.IsNullOrEmpty(f.NextCertificate)) return null;
        try
        {
            var loaded = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(f.NextCertificate), null, X509KeyStorageFlags.Exportable);
            if (loaded.HasPrivateKey) return nextCertificate = loaded;
        }
        catch (Exception ex) { Log.Warning("Saved replacement certificate unreadable ({ErrorType}); dropping it.", ex.GetType().Name); }
        f.NextCertificate = null; f.NextCertificateFromUtc = null;
        Save();
        return null;
    }

    /// <summary>Makes the replacement certificate the served one. False when there is none.</summary>
    private static bool PromoteLocked(string why)
    {
        var next = NextLocked();
        if (next == null) return false;
        var f = Load();
        // The old certificate isn't disposed: a handshake in progress may still be using it.
        certificate = next; nextCertificate = null;
        f.Certificate = f.NextCertificate; f.NextCertificate = null; f.NextCertificateFromUtc = null;
        Save();
        Log.Information("Now serving the P-384 HTTPS certificate ({Why}), fingerprint {Fingerprint}", why, Fingerprint(next));
        return true;
    }

    /// <summary>Serves the replacement certificate now instead of on its date. False when no upgrade is pending.</summary>
    public static bool UpgradeNow()
    {
        bool changed;
        lock (Gate) { CurrentLocked(out changed); changed |= PromoteLocked("switched by hand"); }
        if (changed) CertificateChanged?.Invoke();
        return changed;
    }

    /// <summary>
    /// The fingerprint of the certificate Melon switches to on <see cref="NextFingerprintFromUtc"/>, while an upgrade is pending.
    /// Apps pin it alongside the current one, but only when they read it over a connection whose certificate they already pinned.
    /// </summary>
    public static string? NextFingerprint
    {
        get
        {
            lock (Gate)
            {
                if (!HasCertificateLocked()) return null;
                CurrentLocked(out _);
                return NextLocked() is { } next ? Fingerprint(next) : null;
            }
        }
    }

    /// <summary>When <see cref="NextFingerprint"/> starts being served.</summary>
    public static DateTime? NextFingerprintFromUtc
    {
        get { lock (Gate) return NextLocked() != null ? Load().NextCertificateFromUtc : null; }
    }

    /// <summary>Whether a certificate already exists (so status pages don't make one just by looking).</summary>
    public static bool HasCertificate { get { lock (Gate) return HasCertificateLocked(); } }

    private static bool HasCertificateLocked() => certificate != null || !string.IsNullOrEmpty(Load().Certificate);

    /// <summary>
    /// ECDSA on P-384 or larger, or RSA of 3072 bits or more: what's still recommended while post-quantum (ML-DSA) certificates
    /// aren't supported by TLS libraries and apps. Other key types (ML-DSA, say) count as current.
    /// </summary>
    public static bool IsCurrentStrength(X509Certificate2 cert)
    {
        using (var ec = cert.GetECDsaPublicKey()) if (ec != null) return ec.KeySize >= 384;
        using (var rsa = cert.GetRSAPublicKey()) if (rsa != null) return rsa.KeySize >= 3072;
        return true;
    }

    private static X509Certificate2 Create(string serverId)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var request = new CertificateRequest($"CN=Melon {serverId}, O=Melon", key, HashAlgorithmName.SHA384);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        var host = Environment.MachineName.ToLowerInvariant();
        if (Uri.CheckHostName(host) == UriHostNameType.Dns) { names.AddDnsName(host); names.AddDnsName(host + ".local"); }
        names.AddIpAddress(System.Net.IPAddress.Loopback);
        names.AddIpAddress(System.Net.IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        // Round-trip through PFX so the private key is usable by SslStream on Windows (ephemeral keys aren't).
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>SHA-256 of the certificate's DER bytes, base64url without padding (43 characters).</summary>
    public static string Fingerprint(X509Certificate2 certificate) => Base64Url(SHA256.HashData(certificate.RawData));

    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The Ed25519 key Pkarr records are signed with.</summary>
    public static Ed25519PrivateKeyParameters PkarrKey
    {
        get { lock (Gate) return new Ed25519PrivateKeyParameters(Convert.FromBase64String(Load().PkarrSeed!)); }
    }

    /// <summary>The Pkarr public key, z-base32 (52 characters). This is what clients look up.</summary>
    public static string PkarrPublicKey => Pkarr.ZBase32(PkarrKey.GeneratePublicKey().GetEncoded());
}
