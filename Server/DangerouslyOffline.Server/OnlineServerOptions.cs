using DangerouslyOffline.Client;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using DangerouslyOffline.Core;

namespace DangerouslyOffline.Server;

public sealed record OnlineServerOptions(string BindAddress="0.0.0.0",int Port=48081,bool Enabled=true,
    string Mode=GameServerCapabilities.Shared, int? MaxPlayers=null, RegistrationSettings? Registration=null,
    DangerouslyOffline.Core.Economy.EconomySettings? Economy=null, DangerouslyOffline.Core.JusticeSettings? Justice=null,
    DangerouslyOffline.Core.BankSettings? Bank=null,
    DangerouslyOffline.Core.Economy.DirectorSettings? Director=null, DangerouslyOffline.Core.CarrierSupportSettings? CarrierSupport=null,
    DangerouslyOffline.Core.MissionSettings? Missions=null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int PlayerLimit => MaxPlayers ?? (Mode == GameServerCapabilities.RemoteSolo ? 1 : 32);
    /// <summary>Self-registration on the game port (docs/ONBOARDING.md); absent = off.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public RegistrationSettings EffectiveRegistration => Registration ?? new();
    public void Validate()
    {
        if(Port is <1024 or >65535||!IPAddress.TryParse(BindAddress,out var ip)||ip.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork)
            throw new InvalidDataException(AppText.Get("OnlineServerOptions.Text456"));
        if (Mode is not (GameServerCapabilities.Shared or GameServerCapabilities.RemoteSolo) || PlayerLimit is <1 or >32 ||
            (Mode == GameServerCapabilities.RemoteSolo && PlayerLimit != 1))
            throw new InvalidDataException("Invalid game server mode or session limit.");
        EffectiveRegistration.Validate();
        CarrierSupport?.Validate();
        Missions?.Validate();
    }
    public X509Certificate2 OpenCertificate(string dataRoot)
    {
        Validate();
        var store = Path.Combine(dataRoot, "game-server.pfx");
        if (!File.Exists(store)) CreateCertificateStore(store);
        OwnerOnlyFile.Restrict(store);

        // Windows needs a named key for the TLS stack; elsewhere the key never leaves memory.
        var keyStorage = OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet;
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(store, password: null, keyStorage);

        var host = BindAddress == "0.0.0.0" ? "localhost" : BindAddress;
        var profile = new OnlineServerProfile(
            "https://" + host + ":" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/game/",
            Convert.ToHexStringLower(SHA256.HashData(certificate.RawData)));
        File.WriteAllText(Path.Combine(dataRoot, "game-client.json"),
            JsonSerializer.Serialize(profile, GameLinkJson.Default.OnlineServerProfile), new System.Text.UTF8Encoding(false));
        return certificate;
    }

    /// <summary>Makes the self-signed listener certificate with a key of its own and stores it once; an existing file is never replaced
    /// (when another process stored one meanwhile, that one stays and is the one loaded).</summary>
    private static void CreateCertificateStore(string store)
    {
        using var key = RSA.Create(3072);
        var request = new CertificateRequest("CN=DangerouslyOffline private server", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());

        var created = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(created.AddMinutes(-5), created.AddYears(5));
        var bytes = certificate.Export(X509ContentType.Pkcs12);
        // Owner-only from its creation and moved into place complete: the key never sits in a file others can read.
        try { OwnerOnlyFile.Write(store, bytes, replaceExisting: false); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
