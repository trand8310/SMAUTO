using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace QTP.Common.Infrastructure;

[JsonConverter(typeof(StringEnumConverter))]
public enum KernelSelectionMode { Fixed, UserAgent, RoundRobin }

public sealed record KernelProfile
{
    public string Version { get; set; } = "";
    public bool Enabled { get; set; }
    public string HeadlessCheck { get; set; } = "";
    public string WindowedCheck { get; set; } = "";
}
