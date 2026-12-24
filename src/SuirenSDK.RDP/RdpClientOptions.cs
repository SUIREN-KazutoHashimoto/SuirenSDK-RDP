using System.Text;

namespace SuirenSDK.RDP;

public enum RdpGraphicsMode { Classic, RemoteFx, Progressive, Avc420, Avc444, Avc444V2 }

public sealed record RdpClientOptions
{
    /// <summary>Optional RD Gateway over WSS. No automatic fallback to direct TCP.</summary>
    public RdpGatewayOptions? Gateway { get; init; }
    public RdpAddressMode AddressMode { get; init; }
    public override string ToString() => nameof(RdpClientOptions);
    /// <summary>App-supplied devices. Requires strict TLS. Disabled by default.</summary>
    public RdpDeviceOptions? Devices { get; init; }
    /// <summary>RDS collection alias, sent in the clear in the X.224 routing token. Never supply a secret.</summary>
    public string? CollectionName { get; init; }
    /// <summary>One published RemoteApp alias without the leading double bar. No executable paths or parameters.</summary>
    public string? RemoteAppAlias { get; init; }
    /// <summary>Opt-in RDS per-device licensing exchange, only when requested by the server.</summary>
    public RdpLicenseOptions? Licensing { get; init; }
    /// <summary>For a new, explicitly authorized connection to a verified broker target.</summary>
    public uint? BrokerSessionId { get; init; }
    public int? ReceiveBytesPerSecond { get; init; }
    /// <summary>Opt in to bounded history. Local persistence requires a separate flag.</summary>
    public RdpDiagnosticOptions? Diagnostics { get; init; }
    public int Width { get; init; } = 1024;
    public int Height { get; init; } = 768;
    /// <summary>Requested depth (16, 24 or 32). Inspect session.Info for the server's selection.</summary>
    public int BitsPerPixel { get; init; } = 16;
    /// <summary>Request the optional display control channel. A ready event is required before resizing.</summary>
    public bool EnableDisplayControl { get; init; }
    /// <summary>Allow a TLS-protected reliable UDP side channel for dynamic channels to the same endpoint.</summary>
    public bool EnableReliableUdp { get; init; }
    /// <summary>Opt in to text offers and requests. This never accesses the OS clipboard.</summary>
    public bool EnableClipboardText { get; init; }
    public bool EnableClipboardImages { get; init; }
    public bool EnableClipboardRichText { get; init; }
    public bool EnableClipboardFiles { get; init; }
    public RdpClipboardPolicy ClipboardPolicy { get; init; } = new();
    internal bool ComplexClipboard => EnableClipboardImages || EnableClipboardRichText || EnableClipboardFiles;
    /// <summary>Expose received PCM via events. No device access. Confirm each played or discarded block.</summary>
    public bool EnableAudioOutput { get; init; }
    /// <summary>Allow application-supplied PCM on AUDIO_INPUT. Never opens a microphone.</summary>
    public bool EnableAudioInput { get; init; }

    /// <summary>Opt in to RDP 8 graphics with a 32 bpp request. The default uses classic updates.</summary>
    public RdpGraphicsMode GraphicsMode { get; init; }
    internal bool EnableGraphicsPipeline => GraphicsMode != RdpGraphicsMode.Classic;

    internal bool RemoteGuard { get; init; }
    internal string[] ChannelNames
    {
        get
        {
            var channels = new List<string>();
            if (ApplicationChannels != null || RemoteGuard || EnableTouchInput || EnableDisplayControl || EnableAudioInput || EnableGraphicsPipeline || EnableReliableUdp || Devices?.Dynamic == true) channels.Add("drdynvc");
            if (Devices?.Static == true) channels.Add("rdpdr");
            if (EnableClipboardText || ComplexClipboard) channels.Add("cliprdr");
            if (EnableAudioOutput) channels.Add("rdpsnd");
            if (RemoteAppAlias is not null) channels.Add("rail");
            return channels.ToArray();
        }
    }

    /// <summary>Enable bounded multifragment fast-path output where offered by the server.</summary>
    public bool EnableMultifragmentUpdates { get; init; }
    /// <summary>Request OpaqueRect and cached MemBlt drawing on 24/32 bpp desktops.</summary>
    public bool EnableDrawingOrders { get; init; }
    public RdpApplicationChannels? ApplicationChannels { get; init; }
    public bool EnableTouchInput { get; init; }
    public bool ViewOnly { get; init; }
    public bool BlockWindowsKeys { get; init; }
    public bool ReceivePointerUpdates { get; init; }
    // Japanese 106/109 (type 7, subtype 2) for Japanese HKLs, enhanced 101/102 elsewhere.
    internal bool IsJapanese => (KeyboardLayout & 0xffff) == 0x0411;
    internal void WriteKeyboard(BinaryWriter w)
    {
        w.Write(IsJapanese ? 7u : 4u); w.Write(IsJapanese ? 2u : 0u);
        w.Write(12u); w.Write(new byte[64]);
    }

    public uint KeyboardLayout { get; init; } = 0x0409;
    public string? ClientName { get; init; }
    /// <summary>Decline CredSSP delegation unless Windows Negotiate reports mutually authenticated Kerberos.</summary>
    public bool RequireKerberosForDelegation { get; init; }
    /// <summary>Restrict SSPI to Kerberos before the first token. Requires strict TLS.</summary>
    public bool KerberosOnly { get; init; }
    /// <summary>Optional additional SHA-256 of the DER leaf certificate. Strict PKI validation is always required.</summary>
    public string? ServerCertificateSha256 { get; init; }
    /// <summary>Extra TCP establishment attempts (0–3). The overall connection deadline never resets.</summary>
    public TimeSpan TcpRetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);
    public int TcpRetryCount { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Invoked before CredSSP only when the leaf's revocation service is offline and
    /// all other certificate checks pass. Prompt for this connection only. Honor the
    /// connection deadline supplied in the token. Leaving this unset rejects the error.
    /// </summary>
    public Func<RdpRevocationWarning, CancellationToken, RdpCertificateDecision>? OnRevocationUnavailable { get; init; }

    /// <summary>
    /// Optional, per-handshake user decision for an otherwise valid self-signed server certificate.
    /// Display any name mismatch explicitly and verify the SHA-256 fingerprint independently.
    /// No approval is retained. Leaving this unset rejects the error before CredSSP.
    /// </summary>
    public Func<RdpSelfSignedWarning, CancellationToken, RdpCertificateDecision>? OnSelfSignedCertificate { get; init; }

    internal RdpClientOptions ForSession() => this with
    {
        Gateway = null, Licensing = null, Devices = null, OnRevocationUnavailable = null, OnSelfSignedCertificate = null
    };

    internal string Validate()
    {
        if (ApplicationChannels != null && (RemoteGuard || ViewOnly || EnableReliableUdp ||
            OnRevocationUnavailable != null || OnSelfSignedCertificate != null))
            throw new ArgumentException("Application channels require strict TLS over a compatible transport.");
        if (EnableTouchInput && (RemoteGuard || OnRevocationUnavailable != null || OnSelfSignedCertificate != null))
            throw new ArgumentException("Touch requires strict TLS and a compatible dynamic channel.");
        if (ViewOnly && (EnableTouchInput || EnableAudioInput || Devices != null || EnableClipboardText || ComplexClipboard || RemoteAppAlias != null))
            throw new ArgumentException("Interactive redirection disabled in view-only mode.");
        if (Devices is { AllowSnapshotEdits:true, Drive:null } or { MaximumPrintJobBytes: < 1 or > 4194304 })
            throw new ArgumentException("Invalid drive or printer policy.");
        if (Devices is not null && (OnSelfSignedCertificate is not null || OnRevocationUnavailable is not null ||
            Devices.Dynamic && EnableReliableUdp))
            throw new ArgumentException("Device redirection requires strict TLS and reliable device channels.");
        if (RemoteGuard && (ServerCertificateSha256 is null || !KerberosOnly || Gateway is not null ||
            Licensing is not null || Devices is not null || CollectionName is not null || RemoteAppAlias is not null ||
            BrokerSessionId.HasValue || EnableReliableUdp || EnableAudioInput || EnableGraphicsPipeline || EnableDisplayControl))
            throw new ArgumentException("Remote Credential Guard requires direct pinned TLS and a dedicated dynamic channel.");
        CertificateValidation.ValidatePin(ServerCertificateSha256);
        if ((KerberosOnly || ServerCertificateSha256 is not null) &&
            (OnSelfSignedCertificate is not null || OnRevocationUnavailable is not null))
            throw new ArgumentException("Kerberos-only and certificate pinning require strict TLS.");
        ArgumentNullException.ThrowIfNull(ClipboardPolicy);
        ClipboardPolicy.Validate();
        Licensing?.Validate();
        if (Licensing is not null && (OnSelfSignedCertificate is not null || OnRevocationUnavailable is not null))
            throw new ArgumentException("Licensing requires strict TLS.");
        if (RemoteAppAlias is not null && (!ConnectionBroker.ValidName(RemoteAppAlias, 128) ||
            EnableGraphicsPipeline || EnableDisplayControl || OnSelfSignedCertificate is not null || OnRevocationUnavailable is not null))
            throw new ArgumentException("RemoteApp requires a published alias, strict TLS and fixed-size classic graphics.");
        if (CollectionName is not null && (!ConnectionBroker.ValidName(CollectionName, 64) || BrokerSessionId.HasValue))
            throw new ArgumentException("Use either an RDS collection or a broker session ID.");
        if ((CollectionName is not null || BrokerSessionId.HasValue) &&
            (OnSelfSignedCertificate is not null || OnRevocationUnavailable is not null))
            throw new ArgumentException("Broker connections require strict TLS.");
        if (!Enum.IsDefined(AddressMode) || Gateway != null && AddressMode != RdpAddressMode.Automatic)
            throw new ArgumentException("Address selection applies only to direct connections.");
        if (Gateway is not null)
        {
            Gateway.Validate();
            if (EnableReliableUdp || TcpRetryCount != 0 || OnRevocationUnavailable is not null || OnSelfSignedCertificate is not null)
                throw new ArgumentException("Gateway requires strict validation and no direct TCP retry or UDP.");
        }
        if (ReceiveBytesPerSecond is < 16384 or > 1000000000 || ReceiveBytesPerSecond.HasValue && EnableReliableUdp)
            throw new ArgumentOutOfRangeException(nameof(ReceiveBytesPerSecond));
        if (!MonitorLayout.Fits(Width, Height))
            throw new ArgumentOutOfRangeException(nameof(Width), "Unsupported desktop dimensions.");
        if (BitsPerPixel is not (16 or 24 or 32)) throw new ArgumentOutOfRangeException(nameof(BitsPerPixel));
        if (!Enum.IsDefined(GraphicsMode)) throw new ArgumentOutOfRangeException(nameof(GraphicsMode));
        if (EnableGraphicsPipeline && BitsPerPixel != 32)
            throw new ArgumentException("Graphics pipeline requires a 32 bpp request.", nameof(BitsPerPixel));
        if (KeyboardLayout == 0) throw new ArgumentOutOfRangeException(nameof(KeyboardLayout));
        if (TcpRetryDelay < TimeSpan.FromMilliseconds(100) || TcpRetryDelay > TimeSpan.FromSeconds(15))
            throw new ArgumentOutOfRangeException(nameof(TcpRetryDelay));
        if (TcpRetryCount is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(TcpRetryCount));
        if (ConnectTimeout <= TimeSpan.Zero || ConnectTimeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(ConnectTimeout));
        string name = ClientName ?? Environment.MachineName;
        if (ClientName is null && name.Length > 15)
            name = name[..(char.IsHighSurrogate(name[14]) ? 14 : 15)];
        if (string.IsNullOrWhiteSpace(name) || name.Length > 15 || name.Contains('\0'))
            throw new ArgumentException("Client name must fit the RDP core field.", nameof(ClientName));
        _ = new UnicodeEncoding(false, false, true).GetByteCount(name);
        return name;
    }
}
