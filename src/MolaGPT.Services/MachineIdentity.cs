using MolaGPT.Storage.Repositories;

namespace MolaGPT.Desktop.Services;

/// <summary>How paired phones and the relay tell this computer from others.</summary>
public sealed class MachineIdentity(SettingsRepository settings)
{
    /// <summary>The key phones were paired under; renaming it would unpair them all.</summary>
    private const string IdKey = "agent.machineId";

    private readonly Lazy<string> _id = new(() =>
    {
        if (settings.Get(IdKey)?.Trim() is { Length: > 0 } existing) return existing;
        var created = Guid.NewGuid().ToString("N");
        settings.Set(IdKey, created);
        return created;
    });

    public string Id => _id.Value;

    /// <summary>
    /// The full host name. <see cref="Environment.MachineName"/> is the NetBIOS name, cut to
    /// 15 characters and upper-cased, which is what phones would otherwise show.
    /// </summary>
    public string Name => System.Net.Dns.GetHostName();
}
