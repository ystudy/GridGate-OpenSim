using System.Runtime.CompilerServices;
using Mono.Addins;

[assembly: Addin("GridGateSearch", OpenSim.VersionInfo.VersionNumber)]
[assembly: AddinDependency("OpenSim.Region.Framework", OpenSim.VersionInfo.VersionNumber)]
[assembly: InternalsVisibleTo("GridGate.Search.Tests")]
