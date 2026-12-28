namespace ExitLink.Application.Setup;

public sealed class SetupRequest
{
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? ConfirmPassword { get; init; }
    public string? PublicHost { get; init; }
    public bool VlessEnabled { get; init; }
    public int VlessPort { get; init; } = 443;
    public bool VmessEnabled { get; init; }
    public int VmessPort { get; init; } = 10086;
    public bool SocksEnabled { get; init; }
    public int SocksPort { get; init; } = 5001;
    public bool HttpEnabled { get; init; }
    public int HttpPort { get; init; } = 8080;
    public bool HttpsEnabled { get; init; }
    public int HttpsPort { get; init; } = 8443;
    public bool ManualKey { get; init; }
    public string? PrivateKey { get; init; }
    public string? Target { get; init; }
    public string? ServerNames { get; init; }
    public bool CreateDirect { get; init; }
}

public sealed class SetupValidationException(int step, string message) : Exception(message)
{
    public int Step { get; } = step;
}
