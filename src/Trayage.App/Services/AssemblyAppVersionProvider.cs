using System.Reflection;
using Trayage.Core.Updates;

namespace Trayage.App.Services;

/// <summary>Reads the running assembly's informational/assembly version for display and update checks.</summary>
internal sealed class AssemblyAppVersionProvider : IAppVersionProvider
{
    public string CurrentVersion { get; } = AppVersion.NormalizeDisplay(
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        Assembly.GetExecutingAssembly().GetName().Version);
}
