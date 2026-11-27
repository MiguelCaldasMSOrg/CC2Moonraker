namespace CC2Moonraker;

internal sealed class BridgeOptions {
  public string PrinterHost { get; set; } = "";
  public string SerialNumber { get; set; } = "";
  public string AccessCode { get; set; } = "";
  public string ApiKey { get; set; } = "";
  public int MqttPort { get; set; } = 1883;
  public int DiscoveryPort { get; set; } = 52700;
  public int PrinterHttpPort { get; set; } = 80;
  public int PollSeconds { get; set; } = 2;
  public int RequestTimeoutSeconds { get; set; } = 10;
  public int ControlTimeoutSeconds { get; set; } = 60;
  public long MaxUploadBytes { get; set; } = 512 * 1024 * 1024;
  public double MaxNozzleTemperature { get; set; } = 300;
  public double MaxBedTemperature { get; set; } = 110;
  public string DataDirectory {
    get; set;
  } = Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CC2Moonraker");
  public List<SlotMapping> SlotMap { get; set; } = [];
  public List<string> TrustedProxies { get; set; } = [];

  public void Validate() {
    if (new[] { MqttPort, DiscoveryPort, PrinterHttpPort }.Any(port => port is < 1 or > 65535)) {
      throw new InvalidOperationException("Bridge ports must be between 1 and 65535.");
    }

    if (PollSeconds is < 1 or > 60 || RequestTimeoutSeconds is < 1 or > 120 ||
            ControlTimeoutSeconds is < 1 or > 180) {
      throw new InvalidOperationException("Bridge polling/timeout values are out of range.");
    }

    if (MaxUploadBytes is < 1 or > 1024L * 1024 * 1024) {
      throw new InvalidOperationException("MaxUploadBytes must be between 1 byte and 1 GiB.");
    }

    if (MaxNozzleTemperature is < 1 or > 350 || MaxBedTemperature is < 1 or > 120) {
      throw new InvalidOperationException("Configured heater limits exceed the supported safety bounds.");
    }

    if (string.IsNullOrWhiteSpace(DataDirectory)) {
      throw new InvalidOperationException("Bridge:DataDirectory must not be empty.");
    }

    if (ApiKey.Length > 512 || ApiKey.Any(char.IsControl) || AccessCode.Any(char.IsControl)) {
      throw new InvalidOperationException("Bridge credentials contain invalid characters or exceed the API-key length limit.");
    }

    if (PrinterHost.Length != 0 && Uri.CheckHostName(PrinterHost) == UriHostNameType.Unknown) {
      throw new InvalidOperationException("Bridge:PrinterHost must be an IP address or hostname, not a URL.");
    }

    if (SlotMap.Any(slot => slot.Tool < 0 || slot.CanvasId < 0 || slot.TrayId is < 0 or > 3) ||
            SlotMap.Select(slot => slot.Tool).Distinct().Count() != SlotMap.Count) {
      throw new InvalidOperationException("SlotMap requires unique nonnegative tools and valid Canvas/tray IDs.");
    }

    if (TrustedProxies.Any(address => !System.Net.IPAddress.TryParse(address, out _))) {
      throw new InvalidOperationException("TrustedProxies must contain explicit proxy IP addresses.");
    }
  }
}

internal sealed record SlotMapping {
  public int Tool {
    get; init;
  }
  public int CanvasId {
    get; init;
  }
  public int TrayId {
    get; init;
  }
}

internal sealed class BridgeException(int status, string message, Exception? inner = null) : Exception(message, inner) {
  public int Status { get; } = status;
}
