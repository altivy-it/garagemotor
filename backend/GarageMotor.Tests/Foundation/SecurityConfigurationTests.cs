using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GarageMotor.Api.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace GarageMotor.Tests.Foundation;

public sealed class SecurityConfigurationTests
{
    private const string ApprovedKeysPath = "/var/lib/garagemotor/keys";

    [Fact]
    [Trait("Category", "Unit")]
    public void MissingPrivateKeyVolumeFailsClosedInsteadOfUsingUnencryptedDefaults()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Configure(new Dictionary<string, string?>()));
        Assert.Contains("private volume", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void KeyVolumeOutsideTheApprovedPathIsRejected()
    {
        var (certificate, password) = CreateCertificate();
        var exception = Assert.Throws<InvalidOperationException>(() => Configure(new Dictionary<string, string?>
        {
            ["Security:DataProtection:KeysPath"] = "/tmp/garagemotor-keys",
            ["Security:DataProtection:CertificateBase64"] = certificate,
            ["Security:DataProtection:CertificatePassword"] = password,
        }));
        Assert.Contains("outside the approved private volume", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void KeysRequireAnExternalProtectionCertificate(bool includeCertificate, bool includePassword)
    {
        var (certificate, password) = CreateCertificate();
        var settings = new Dictionary<string, string?> { ["Security:DataProtection:KeysPath"] = ApprovedKeysPath };
        if (includeCertificate)
        {
            settings["Security:DataProtection:CertificateBase64"] = certificate;
        }

        if (includePassword)
        {
            settings["Security:DataProtection:CertificatePassword"] = password;
        }

        var exception = Assert.Throws<InvalidOperationException>(() => Configure(settings));
        Assert.Contains("certificate must be configured externally", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AntiforgeryCookieIsAlwaysSecureHostOnlyHttpOnlyAndStrict()
    {
        var (certificate, password) = CreateCertificate();
        using var provider = Configure(new Dictionary<string, string?>
        {
            ["Security:DataProtection:KeysPath"] = ApprovedKeysPath,
            ["Security:DataProtection:CertificateBase64"] = certificate,
            ["Security:DataProtection:CertificatePassword"] = password,
        }).BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<AntiforgeryOptions>>().Value;
        Assert.Equal("__Host-gm-antiforgery", options.Cookie.Name);
        Assert.Equal("/", options.Cookie.Path);
        Assert.Null(options.Cookie.Domain);
        Assert.Equal(CookieSecurePolicy.Always, options.Cookie.SecurePolicy);
        Assert.True(options.Cookie.HttpOnly);
        Assert.Equal(SameSiteMode.Strict, options.Cookie.SameSite);
        Assert.Equal("X-CSRF-Token", options.HeaderName);
    }

    private static ServiceCollection Configure(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddGarageMotorSecurity(configuration);
        return services;
    }

    private static (string Certificate, string Password) CreateCertificate()
    {
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=GarageMotor test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return (Convert.ToBase64String(certificate.Export(X509ContentType.Pkcs12, password)), password);
    }
}
