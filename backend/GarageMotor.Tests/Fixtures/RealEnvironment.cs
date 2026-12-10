using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Npgsql;

namespace GarageMotor.Tests.Fixtures;

internal static class RealEnvironment
{
    private const string DefaultBaseUrl = "https://localhost:7443/garagemotor/";
    private const string DefaultGatewayCaPath = "/trust/rootCA.pem";

    public static Uri ProxyBaseUri
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("GARAGEMOTOR_BASE_URL") ?? DefaultBaseUrl;
            var uri = new Uri(value, UriKind.Absolute);
            if (!uri.AbsolutePath.EndsWith('/'))
            {
                throw new InvalidOperationException("GARAGEMOTOR_BASE_URL must end with '/' so relative API paths keep the gateway prefix.");
            }

            return uri;
        }
    }

    /// <summary>
    /// Creates a client for the shared HTTPS gateway. TLS is validated against the mounted public CA only;
    /// when GARAGEMOTOR_GATEWAY_IP is set, TCP connects to that address while Host/SNI keep the public name.
    /// </summary>
    public static HttpClient CreateProxyClient(bool allowAutoRedirect = true, bool useCookies = true)
    {
        var baseUri = ProxyBaseUri;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            UseCookies = useCookies,
            UseProxy = false,
        };

        if (baseUri.Scheme == Uri.UriSchemeHttps)
        {
            var caPath = Environment.GetEnvironmentVariable("GARAGEMOTOR_GATEWAY_CA") ?? DefaultGatewayCaPath;
            if (!File.Exists(caPath))
            {
                throw new InvalidOperationException("The public gateway CA must be mounted for HTTPS integration tests.");
            }

            var trustedRoot = X509CertificateLoader.LoadCertificateFromFile(caPath);
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { trustedRoot },
                    RevocationMode = X509RevocationMode.NoCheck,
                },
            };
        }

        var gatewayAddress = Environment.GetEnvironmentVariable("GARAGEMOTOR_GATEWAY_IP");
        if (!string.IsNullOrWhiteSpace(gatewayAddress))
        {
            var address = IPAddress.Parse(gatewayAddress);
            handler.ConnectCallback = async (context, cancellationToken) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }

        return new HttpClient(handler) { BaseAddress = baseUri };
    }

    public static NpgsqlDataSource CreateDataSource()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotor");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings__GarageMotor is required for real integration tests.");
        }

        return NpgsqlDataSource.Create(connectionString);
    }

    public static NpgsqlDataSource CreateMigrationDataSource()
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__GarageMotorMigrations");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("ConnectionStrings__GarageMotorMigrations is required for migration integration tests.");
        }

        return NpgsqlDataSource.Create(connectionString);
    }

    public static TemporaryDirectory CreateTemporaryDirectory()
    {
        return new TemporaryDirectory();
    }
}

internal sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; }

    public TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "garagemotor-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            Directory.Delete(Path, recursive: true);
        }
    }
}
