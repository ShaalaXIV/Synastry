using FFXIVClientStructs.Havok.Animation;
using FFXIVClientStructs.Havok.Common.Base.Types;
using FFXIVClientStructs.Havok.Common.Serialize.Resource;
using FFXIVClientStructs.Havok.Common.Serialize.Util;

namespace EmoteLink.Preview;

/// <summary>
/// The highest skeleton bone a .pap animates. The game writes each track into the bone its binding
/// names, on whatever skeleton the character has loaded, without checking that the skeleton has that
/// bone. A pap built for a bigger skeleton (NFLB paps reach bone 448) played on a smaller one (YAS has
/// 172) writes past the end of the pose, corrupts the game's memory and crashes it seconds later
/// inside its memory manager.
///
/// The pap's Havok data is loaded with the game's own Havok loader and every binding's
/// transformTrackToBoneIndices is read, so any format the game can play is understood. Framework
/// thread only. Results are kept per file until the file changes.
/// </summary>
internal static unsafe class PapBones
{
    private static readonly Dictionary<string, (long Length, DateTime Written, int? Highest)> Known =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The highest bone the pap at <paramref name="path"/> animates, or null if it can't be read.</summary>
    public static int? Highest(string path)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists) return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        if (Known.TryGetValue(path, out var known) && known.Length == info.Length && known.Written == info.LastWriteTimeUtc)
            return known.Highest;

        int? highest = null;
        try { highest = Read(File.ReadAllBytes(path)); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        Known[path] = (info.Length, info.LastWriteTimeUtc, highest);
        return highest;
    }

    private static int? Read(byte[] pap)
    {
        // "pap " header: the Havok data runs from the offset at 18 to the timeline at 22.
        if (pap.Length < 26 || pap[0] != (byte)'p' || pap[1] != (byte)'a' || pap[2] != (byte)'p' || pap[3] != (byte)' ')
            return null;
        var havok = BitConverter.ToInt32(pap, 18);
        var timeline = BitConverter.ToInt32(pap, 22);
        if (havok < 26 || timeline - havok < 8 || timeline > pap.Length) return null;

        var registry = hkBuiltinTypeRegistry.Instance();
        if (registry == null) return null;
        var options = new hkSerializeUtil.LoadOptions
        {
            TypeInfoRegistry = registry->GetTypeInfoRegistry(),
            ClassNameRegistry = registry->GetClassNameRegistry(),
            Flags = new hkFlags<hkSerializeUtil.LoadOptionBits, int> { Storage = (int)hkSerializeUtil.LoadOptionBits.Default }
        };

        // Kept pinned until the resource is released: a packfile can be loaded in place.
        fixed (byte* data = &pap[havok])
        {
            var resource = hkSerializeUtil.LoadFromBuffer(data, timeline - havok, null, &options);
            if (resource == null) return null;
            try
            {
                var root = (hkRootLevelContainer*)resource->GetContentsPointer("hkRootLevelContainer", options.TypeInfoRegistry);
                if (root == null) return null;
                var container = (hkaAnimationContainer*)root->findObjectByType("hkaAnimationContainer", null);
                if (container == null) return null;
                var highest = -1;
                for (var b = 0; b < container->Bindings.Length; b++)
                {
                    var binding = container->Bindings.Data[b].ptr;
                    if (binding == null) continue;
                    var bones = binding->TransformTrackToBoneIndices;
                    for (var t = 0; t < bones.Length; t++) highest = Math.Max(highest, bones.Data[t]);
                }
                return highest >= 0 ? highest : null;
            }
            finally
            {
                resource->RemoveReference();
            }
        }
    }
}
