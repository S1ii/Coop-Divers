using System;
using System.Text;

namespace CoopDivers.Core.World;

/// <summary>
/// Stable FNV-1a hashing for scene names, GameObject hierarchy paths, and quantized coordinates.
/// </summary>
public static class DeterministicId
{
    public static uint Hash32(string text)
    {
        unchecked
        {
            uint hash = 2166136261u;
            if (!string.IsNullOrEmpty(text))
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                for (int i = 0; i < bytes.Length; i++)
                {
                    hash ^= bytes[i];
                    hash *= 16777619u;
                }
            }
            return hash == 0 ? 1u : hash;
        }
    }

    public static uint FromObject(string sceneName, string hierarchyPath, float x, float y)
    {
        int qx = (int)Math.Round(x * 10.0);
        int qy = (int)Math.Round(y * 10.0);
        return Hash32($"{sceneName}|{hierarchyPath}|{qx},{qy}");
    }

    public static uint FromFishSpawn(string sceneName, string allocatorPath, int spawnIndex, int fishTid) =>
        Hash32($"fish|{sceneName}|{allocatorPath}|{spawnIndex}|{fishTid}");
}
