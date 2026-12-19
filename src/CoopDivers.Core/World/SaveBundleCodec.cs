using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using CoopDivers.Core.Protocol;

namespace CoopDivers.Core.World;

/// <summary>
/// Versioned, SHA-256 checksummed, chunked save bundle codec for transferring Host DR.Save
/// (GameSave + PlayerSave + PhotoSave) safely to joining Clients.
/// </summary>
public static class SaveBundleCodec
{
    private const uint BundleMagic = 0x32534D44; // "DMS2"
    private const ushort BundleVersion = 2;

    public static byte[] Pack(string gameJson, string playerJson, string photoJson)
    {
        var g = Encoding.UTF8.GetBytes(gameJson ?? "{}");
        var p = Encoding.UTF8.GetBytes(playerJson ?? "{}");
        var ph = Encoding.UTF8.GetBytes(photoJson ?? "{}");
        var totalPayload = g.Length + p.Length + ph.Length;
        if (totalPayload > ProtocolConstants.MaxSaveBundleBytes)
            throw new InvalidOperationException("Save bundle exceeds maximum size");

        // Header: Magic(4) + Version(2) + LenG(4) + LenP(4) + LenPh(4) + SHA256(32) = 50 bytes
        var rawPayload = new byte[totalPayload];
        Buffer.BlockCopy(g, 0, rawPayload, 0, g.Length);
        Buffer.BlockCopy(p, 0, rawPayload, g.Length, p.Length);
        Buffer.BlockCopy(ph, 0, rawPayload, g.Length + p.Length, ph.Length);

        byte[] sha;
        using (var hasher = SHA256.Create())
            sha = hasher.ComputeHash(rawPayload);

        var bundle = new byte[50 + totalPayload];
        BinaryPrimitives.WriteUInt32LittleEndian(bundle.AsSpan(0, 4), BundleMagic);
        BinaryPrimitives.WriteUInt16LittleEndian(bundle.AsSpan(4, 2), BundleVersion);
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(6, 4), g.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(10, 4), p.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bundle.AsSpan(14, 4), ph.Length);
        Buffer.BlockCopy(sha, 0, bundle, 18, 32);
        Buffer.BlockCopy(rawPayload, 0, bundle, 50, totalPayload);
        return bundle;
    }

    public static bool TryUnpack(byte[] bundle, out string gameJson, out string playerJson, out string photoJson, out string error)
    {
        gameJson = string.Empty;
        playerJson = string.Empty;
        photoJson = string.Empty;
        error = string.Empty;

        if (bundle == null || bundle.Length < 50)
        {
            error = "Bundle too short";
            return false;
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(bundle.AsSpan(0, 4)) != BundleMagic)
        {
            error = "Invalid bundle magic";
            return false;
        }
        if (BinaryPrimitives.ReadUInt16LittleEndian(bundle.AsSpan(4, 2)) != BundleVersion)
        {
            error = "Unsupported bundle version";
            return false;
        }

        int lenG = BinaryPrimitives.ReadInt32LittleEndian(bundle.AsSpan(6, 4));
        int lenP = BinaryPrimitives.ReadInt32LittleEndian(bundle.AsSpan(10, 4));
        int lenPh = BinaryPrimitives.ReadInt32LittleEndian(bundle.AsSpan(14, 4));
        if (lenG < 0 || lenP < 0 || lenPh < 0 || (long)lenG + lenP + lenPh != bundle.Length - 50)
        {
            error = "Corrupted bundle section lengths";
            return false;
        }

        using (var hasher = SHA256.Create())
        {
            var actualSha = hasher.ComputeHash(bundle, 50, bundle.Length - 50);
            for (int i = 0; i < 32; i++)
            {
                if (actualSha[i] != bundle[18 + i])
                {
                    error = "SHA-256 checksum mismatch";
                    return false;
                }
            }
        }

        gameJson = Encoding.UTF8.GetString(bundle, 50, lenG);
        playerJson = Encoding.UTF8.GetString(bundle, 50 + lenG, lenP);
        photoJson = Encoding.UTF8.GetString(bundle, 50 + lenG + lenP, lenPh);
        return true;
    }

    public static uint Fingerprint32(byte[] bundle)
    {
        if (bundle.Length < 50) return 0;
        return BinaryPrimitives.ReadUInt32LittleEndian(bundle.AsSpan(18, 4));
    }

    public static List<SaveChunkPacket> SplitIntoChunks(uint transferId, byte[] bundle)
    {
        var chunks = new List<SaveChunkPacket>();
        int chunkSize = ProtocolConstants.MaxSaveChunkBytes;
        ushort totalChunks = (ushort)Math.Max(1, (bundle.Length + chunkSize - 1) / chunkSize);
        uint fp = Fingerprint32(bundle);

        for (ushort i = 0; i < totalChunks; i++)
        {
            int offset = i * chunkSize;
            int len = Math.Min(chunkSize, bundle.Length - offset);
            var slice = new byte[len];
            Buffer.BlockCopy(bundle, offset, slice, 0, len);
            chunks.Add(new SaveChunkPacket
            {
                TransferId = transferId,
                FingerprintHash = fp,
                TotalBytes = bundle.Length,
                ChunkIndex = i,
                TotalChunks = totalChunks,
                Data = slice
            });
        }
        return chunks;
    }
}

public sealed class SaveTransferAssembler
{
    private uint _transferId;
    private uint _fingerprint;
    private int _totalBytes;
    private ushort _totalChunks;
    private readonly Dictionary<ushort, byte[]> _chunks = new();

    public void Reset()
    {
        _transferId = 0;
        _fingerprint = 0;
        _totalBytes = 0;
        _totalChunks = 0;
        _chunks.Clear();
    }

    public bool AddChunk(SaveChunkPacket chunk, out byte[]? completedBundle)
    {
        completedBundle = null;
        if (chunk.TotalChunks == 0 || chunk.ChunkIndex >= chunk.TotalChunks || chunk.TotalBytes <= 0 || chunk.TotalBytes > ProtocolConstants.MaxSaveBundleBytes)
            return false;

        if (_transferId != chunk.TransferId)
        {
            Reset();
            _transferId = chunk.TransferId;
            _fingerprint = chunk.FingerprintHash;
            _totalBytes = chunk.TotalBytes;
            _totalChunks = chunk.TotalChunks;
        }

        _chunks[chunk.ChunkIndex] = chunk.Data;
        if (_chunks.Count < _totalChunks)
            return false;

        var result = new byte[_totalBytes];
        int offset = 0;
        for (ushort i = 0; i < _totalChunks; i++)
        {
            if (!_chunks.TryGetValue(i, out var part) || offset + part.Length > _totalBytes)
                return false;
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        if (offset != _totalBytes || SaveBundleCodec.Fingerprint32(result) != _fingerprint)
            return false;

        completedBundle = result;
        return true;
    }
}
