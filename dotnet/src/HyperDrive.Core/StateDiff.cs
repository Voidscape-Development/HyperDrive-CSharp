using System.Text.Json.Nodes;

namespace HyperDrive.Core;

/// <summary>A difference between two states: a key added to or removed from an object,
/// or a value that isn't the same.</summary>
public readonly record struct Change(string[] Path, string Action, JsonNode? Old, JsonNode? New);

/// <summary>What turns one state into another, as StateManager.DiffStates in Python.</summary>
public static class StateDiff
{
    // Named as the layouts, the web app and the Stream Deck plugin know them
    public const string Added = "dictionary_item_added";
    public const string Changed = "values_changed";
    public const string Removed = "dictionary_item_removed";

    sealed class Tree : Dictionary<string, Tree?>;

    sealed class Context(int? maxDelta, int? stop)
    {
        public readonly List<Change> Changes = [];
        public readonly List<(int Start, int End, string[] Path, JsonObject Value)> Whole = [];
        public readonly int? MaxDelta = maxDelta, Stop = stop;
    }

    /// <summary>
    /// Every change from old to new, and the delta sent to the clients. Only objects are gone
    /// into: anything else (an array too) changes as a whole. No path is inside another's, and a
    /// removal from an object comes before the additions to it.
    ///
    /// The delta is the changes, except that an object with more than maxDelta changes in it is
    /// one change of the whole object (never the state itself, which has no path). With
    /// everyChange false, such an object isn't gone through: Changes is null then.
    ///
    /// changedPaths limits the comparison to those paths and what's in them; old and new must be
    /// the same everywhere else. Without it, or with the empty path in it, everything is compared.
    /// </summary>
    public static (List<Change>? Changes, List<Change> Delta) Diff(
        JsonObject old, JsonObject @new, IReadOnlyCollection<string[]>? changedPaths = null,
        int? maxDelta = null, bool everyChange = true)
    {
        var c = new Context(maxDelta, everyChange ? null : maxDelta);
        if (changedPaths is null || changedPaths.Count == 0 || changedPaths.Any(p => p.Length == 0))
            DiffObject(old, @new, [], c);
        else
            DiffTree(old, @new, [], BuildTree(changedPaths), c);

        var changes = c.Changes;
        if (c.Whole.Count == 0) return (everyChange ? changes : null, changes);

        // From the end, where an object comes before the objects in it
        var parts = new List<IEnumerable<Change>>();
        var position = changes.Count;
        for (var i = c.Whole.Count - 1; i >= 0; i--)
        {
            var (start, end, path, value) = c.Whole[i];
            if (end > position) continue; // In an object that's sent whole itself
            parts.Add(changes.GetRange(end, position - end));
            parts.Add([new Change(path, Changed, null, value)]);
            position = start;
        }
        parts.Add(changes.GetRange(0, position));
        parts.Reverse();
        return (everyChange ? changes : null, parts.SelectMany(p => p).ToList());
    }

    /// <summary>The paths as a tree, null where everything from there on is compared.</summary>
    static Tree BuildTree(IEnumerable<string[]> paths)
    {
        var tree = new Tree();
        foreach (var path in paths)
        {
            var node = tree;
            var covered = false;
            foreach (var key in path[..^1])
            {
                if (node.TryGetValue(key, out var child))
                {
                    if (child is null) { covered = true; break; }
                }
                else node[key] = child = new Tree();
                node = child;
            }
            if (!covered) node[path[^1]] = null;
        }
        return tree;
    }

    static int DiffTree(JsonObject old, JsonObject @new, string[] path, Tree tree, Context c)
    {
        int start = c.Changes.Count, count = 0;
        foreach (var (key, subtree) in tree)
        {
            var hasOld = old.TryGetPropertyValue(key, out var o);
            var hasNew = @new.TryGetPropertyValue(key, out var n);
            string[] at = [.. path, key];
            if (!hasNew)
            {
                if (hasOld) count += Add(c, at, Removed, o, null);
            }
            else if (!hasOld) count += Add(c, at, Added, null, n);
            else if (o is JsonObject oo && n is JsonObject no)
            {
                count += subtree is null ? DiffObject(oo, no, at, c) : DiffTree(oo, no, at, subtree, c);
                if (c.Stop is { } stop && count > stop && path.Length > 0) break;
            }
            // The value at the path, or one on the way that isn't an object on both sides
            else if (!Json.SameValue(o, n)) count += Add(c, at, Changed, o, n);
        }
        return Collapse(start, count, path, @new, c);
    }

    static int DiffObject(JsonObject old, JsonObject @new, string[] path, Context c)
    {
        int start = c.Changes.Count, count = 0;
        foreach (var (key, o) in old)
            if (!@new.ContainsKey(key)) count += Add(c, [.. path, key], Removed, o, null);
        foreach (var (key, n) in @new)
        {
            if (!old.TryGetPropertyValue(key, out var o)) count += Add(c, [.. path, key], Added, null, n);
            else if (o is JsonObject oo && n is JsonObject no)
            {
                count += DiffObject(oo, no, [.. path, key], c);
                if (c.Stop is { } stop && count > stop && path.Length > 0) break;
            }
            else if (!Json.SameValue(o, n)) count += Add(c, [.. path, key], Changed, o, n);
        }
        return Collapse(start, count, path, @new, c);
    }

    static int Add(Context c, string[] path, string action, JsonNode? old, JsonNode? @new)
    {
        c.Changes.Add(new Change(path, action, old, @new));
        return 1;
    }

    /// <summary>How many changes the delta has for an object: 1 when it's sent whole.</summary>
    static int Collapse(int start, int count, string[] path, JsonObject @new, Context c)
    {
        if (c.MaxDelta is not { } max || count <= max || path.Length == 0) return count;
        c.Whole.Add((start, c.Changes.Count, path, @new));
        return 1;
    }
}
