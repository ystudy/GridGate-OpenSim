using System.Collections.Concurrent;
using System.Collections.Generic;
using OpenMetaverse;
using OpenSim.Region.Framework.Scenes;

namespace GridGate.Region.Search
{
    /// <summary>
    /// The region's objects with "Show in search" ticked (libomv's <see cref="PrimFlags.JointWheel"/> on the root part),
    /// kept from the scene's own events so a wake never walks every object. Thread-safe: events arrive on any thread.
    /// </summary>
    internal sealed class FlaggedObjects
    {
        private readonly ConcurrentDictionary<UUID, SceneObjectGroup> _groups = new ConcurrentDictionary<UUID, SceneObjectGroup>();

        public int Count => _groups.Count;

        /// <summary>Whether a group belongs in search: in the scene, not worn, not temporary, and its root part flagged.</summary>
        /// <remarks>Checked again at every wake, so an object made temporary later (by a script, with no event) drops out too.</remarks>
        public static bool IsFlagged(SceneObjectGroup? group) =>
            group is { IsDeleted: false, IsAttachment: false, RootPart: { } root, IsTemporary: false } && (root.Flags & PrimFlags.JointWheel) != 0;

        /// <summary>Adds the group when it is flagged, and drops it when it isn't (any more).</summary>
        public void Check(SceneObjectGroup? group)
        {
            if (group is null) return;
            if (IsFlagged(group)) _groups[group.UUID] = group;
            else Remove(group);
        }

        /// <summary>Drops this group (not a newer one with the same ID).</summary>
        public void Remove(SceneObjectGroup? group)
        {
            if (group is null) return;
            _groups.TryRemove(new KeyValuePair<UUID, SceneObjectGroup>(group.UUID, group));
        }

        /// <summary>The groups still flagged; one deleted, linked into another or unflagged since is dropped here.</summary>
        public List<SceneObjectGroup> Current()
        {
            var current = new List<SceneObjectGroup>(_groups.Count);
            foreach (var entry in _groups)
            {
                if (IsFlagged(entry.Value)) current.Add(entry.Value);
                else _groups.TryRemove(entry);
            }
            return current;
        }
    }
}
