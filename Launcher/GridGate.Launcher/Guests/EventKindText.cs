using GridGate.Launcher.Core.Search;
using Microsoft.Extensions.Localization;

namespace GridGate.Launcher.Guests;

/// <summary>How an event kind is written on resident pages.</summary>
public static class EventKindText
{
    /// <summary>
    /// The kind's name in the reader's language when it is one of the nine default kinds (resource <c>EventKind.&lt;name&gt;</c>);
    /// a kind the owner renamed or added shows exactly as typed. The kind's stored name is never changed.
    /// </summary>
    public static string KindLabel(IStringLocalizer t, string kindName) =>
        SearchSettings.DefaultKinds.Any(k => k.Name == kindName) ? t["EventKind." + kindName].Value : kindName;
}
