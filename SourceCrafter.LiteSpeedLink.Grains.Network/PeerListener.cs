using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Escucha de <see cref="IGrainsPeer"/> en la direccion propia: acepta, hace el handshake TLS mutuo (certificado de cliente
/// obligatorio, cadena contra la CA del cluster), fija la identidad del par por su certificado y sirve la conexion con una instancia
/// propia del host generado. Mismos limites que <c>Server.StartTcpServer</c> por defecto: <see cref="Server.MaxConnections"/>,
/// <see cref="Server.MaxConnectionsPerAddress"/> y <see cref="Server.TlsHandshakeTimeoutMs"/>.
/// </summary>
internal sealed class PeerListener : IAsyncDisposable
{
    // Espera tras un fallo de accept del SO (sin handles o buffers) antes de volver a aceptar.
    const int AcceptRetryDelayMs = 100;

    readonly TcpListener _listener;
    readonly SslServerAuthenticationOptions _tls;
    readonly (string? Name, IPAddress? Ip)[] _hosts;
    readonly IPeerSink _sink;
    readonly CancellationTokenSource _stop = new();
    readonly SemaphoreSlim _slots = new(Server.MaxConnections);
    readonly AddressLimiter _addresses = new(Server.MaxConnectionsPerAddress);
    readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // 1 por el bucle de aceptacion (o por el listener sin arrancar) mas uno por conexion viva.
    int _active = 1;
    int _state;

    public PeerListener(GrainTopology topology, int selfIndex, X509Certificate2 certificate, X509Certificate2 clusterCa, IPeerSink sink)
    {
        if (!certificate.HasPrivateKey) throw new ArgumentException($"The host certificate '{certificate.Subject}' has no private key.", nameof(certificate));
        PeerWire.Ensure();
        (string host, int port) = GrainsAddress.Parse(topology.Hosts[selfIndex].Address);
        _listener = IPAddress.TryParse(host, out IPAddress? ip) ? new TcpListener(ip, port) : TcpListener.Create(port);
        _listener.Server.NoDelay = true;
        _hosts = topology.Hosts.Select(h => ClusterTrust.NameOf(h.Address)).ToArray();
        _sink = sink;
        _tls = new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            ClientCertificateRequired = true,
            EnabledSslProtocols = SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            CertificateChainPolicy = ClusterTrust.Policy(clusterCa),
            RemoteCertificateValidationCallback = static (_, remote, _, errors) => remote is not null && errors == SslPolicyErrors.None,
        };
    }

    public void Start()
    {
        _listener.Start();
        Volatile.Write(ref _state, 1);
        _ = AcceptAsync(_stop.Token);
    }

    /// <summary>Deja de aceptar y cancela las conexiones vivas (no espera a que terminen: eso lo hace <see cref="DisposeAsync"/>).</summary>
    public void Stop()
    {
        // Nunca arranco: nadie soltara la cuenta del bucle de aceptacion.
        if (Interlocked.Exchange(ref _state, 2) == 0) Exit();

        _stop.Cancel();
        _listener.Stop();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await _drained.Task.ConfigureAwait(false);
        _stop.Dispose();
        _slots.Dispose();
    }

    async Task AcceptAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                // Lleno: no se acepta; el SO deja las conexiones nuevas en el backlog.
                await _slots.WaitAsync(token).ConfigureAwait(false);

                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                }
                catch (SocketException ex) when (!token.IsCancellationRequested)
                {
                    // Fallo de una conexion pendiente (reset antes del accept) o del SO (sin handles ni buffers): se sigue; en el
                    // segundo caso tras una espera corta, para no girar en caliente mientras falten recursos.
                    _slots.Release();
                    if (ex.SocketErrorCode is not (SocketError.ConnectionReset or SocketError.ConnectionAborted))
                        await Task.Delay(AcceptRetryDelayMs, token).ConfigureAwait(false);
                    continue;
                }
                catch
                {
                    _slots.Release();
                    throw;
                }

                IPAddress? address;
                try
                {
                    if (!_addresses.TryEnter(client.Client.RemoteEndPoint, out address))
                    {
                        client.Dispose();
                        _slots.Release();
                        continue;
                    }
                }
                catch (SocketException)
                {
                    client.Dispose();
                    _slots.Release();
                    continue;
                }

                Interlocked.Increment(ref _active);
                _ = ServeAsync(client, address, token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException || token.IsCancellationRequested)
        {
            // Parada: cancelacion o socket cerrado por Stop.
        }
        finally
        {
            Exit();
        }
    }

    async Task ServeAsync(TcpClient tcp, IPAddress? address, CancellationToken token)
    {
        try
        {
            using TcpClient client = tcp;
            client.NoDelay = true;
            var ssl = new SslStream(client.GetStream(), false);
            await using (ssl.ConfigureAwait(false))
            {
                // Al vencer, el using cierra el socket y aborta el handshake pendiente; su tarea abandonada se observa.
                Task handshake = ssl.AuthenticateAsServerAsync(_tls, token);
                try
                {
                    await handshake.WaitAsync(TimeSpan.FromMilliseconds(Server.TlsHandshakeTimeoutMs), token).ConfigureAwait(false);
                }
                catch
                {
                    _ = handshake.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    throw;
                }

                var host = new GrainsPeerHost { Session = new PeerSession(_sink, ClusterTrust.IdentityOf(ssl.RemoteCertificate, _hosts)) };
                await host.ServeAsync(PipeReader.Create(ssl), PipeWriter.Create(ssl), token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Par caido, handshake rechazado o vencido, o parada.
        }
        finally
        {
            _addresses.Exit(address);
            _slots.Release();
            Exit();
        }
    }

    void Exit()
    {
        if (Interlocked.Decrement(ref _active) == 0) _drained.TrySetResult();
    }
}

/// <summary>
/// Confianza e identidad del cluster: CA propia (no el almacen de la maquina) y SAN del certificado -> indice de topologia.
/// <para>
/// Regla de emision de la CA del cluster: el certificado de un host lleva como SAN su nombre o IP de la topologia y los EKU serverAuth
/// y clientAuth (se presenta en los dos papeles); el de un cliente lleva solo clientAuth. Un certificado sin serverAuth nunca es un
/// host, aunque su SAN coincida: un cliente no puede hacerse pasar por par.
/// </para>
/// </summary>
internal static class ClusterTrust
{
    const string SubjectAlternativeNameOid = "2.5.29.17";
    const string EnhancedKeyUsageOid = "2.5.29.37";
    const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    // Solo la CA del cluster, sin revocacion (no publica CRL) y sin descargar certificados (AIA): validar no sale a la red.
    public static X509ChainPolicy Policy(X509Certificate2 clusterCa)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
        };
        policy.CustomTrustStore.Add(clusterCa);
        return policy;
    }

    public static (string? Name, IPAddress? Ip) NameOf(string address)
    {
        string host = GrainsAddress.Parse(address).Host;
        return IPAddress.TryParse(host, out IPAddress? ip) ? (null, ip) : (host, null);
    }

    /// <summary>
    /// Indice del host cuyo nombre (DNS exacto, sin comodines) o IP coincide con un SAN del certificado, si este lleva el EKU
    /// serverAuth; -1 si no lo lleva, si ninguno coincide o si coinciden varios hosts (un certificado de varios hosts no identifica a
    /// ninguno).
    /// </summary>
    public static int IdentityOf(X509Certificate? remote, (string? Name, IPAddress? Ip)[] hosts)
    {
        if (remote is null) return -1;

        X509Certificate2? loaded = remote is X509Certificate2 ? null : X509CertificateLoader.LoadCertificate(remote.GetRawCertData());
        try
        {
            X509ExtensionCollection extensions = (loaded ?? (X509Certificate2)remote).Extensions;
            if (!HasServerAuth(extensions)) return -1;

            int found = -1;
            foreach (X509Extension extension in extensions)
            {
                if (extension.Oid?.Value != SubjectAlternativeNameOid) continue;

                var names = extension as X509SubjectAlternativeNameExtension ?? new X509SubjectAlternativeNameExtension(extension.RawData, extension.Critical);
                foreach (string dns in names.EnumerateDnsNames())
                {
                    for (int i = 0; i < hosts.Length; i++)
                    {
                        if (hosts[i].Name is { } name && string.Equals(name, dns, StringComparison.OrdinalIgnoreCase) && !Take(ref found, i)) return -1;
                    }
                }

                foreach (IPAddress address in names.EnumerateIPAddresses())
                {
                    for (int i = 0; i < hosts.Length; i++)
                    {
                        if (hosts[i].Ip is { } ip && ip.Equals(address) && !Take(ref found, i)) return -1;
                    }
                }
            }

            return found;
        }
        finally
        {
            loaded?.Dispose();
        }
    }

    static bool HasServerAuth(X509ExtensionCollection extensions)
    {
        foreach (X509Extension extension in extensions)
        {
            if (extension.Oid?.Value != EnhancedKeyUsageOid) continue;

            var usages = extension as X509EnhancedKeyUsageExtension ?? new X509EnhancedKeyUsageExtension(extension, extension.Critical);
            foreach (Oid usage in usages.EnhancedKeyUsages)
            {
                if (usage.Value == ServerAuthOid) return true;
            }
        }

        return false;
    }

    // false si ya coincidia otro host.
    static bool Take(ref int found, int index)
    {
        if (found >= 0 && found != index) return false;
        found = index;
        return true;
    }
}