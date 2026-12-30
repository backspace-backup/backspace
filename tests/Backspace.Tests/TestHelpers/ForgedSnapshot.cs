using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Backspace.Services;

namespace Backspace.Tests.TestHelpers;

/// <summary>A snapshot as a Mac or Linux computer writes it, made on any
/// system: a real backup of ordinary files whose names, permissions and path
/// are changed in the repository itself, in restic's own format, so names this
/// system can't have ("Meeting 10:30.txt" on Windows) are really there (U463).
/// restic reads and restores it like any other.</summary>
internal static class ForgedSnapshot
{
    /// <summary>A copy of <paramref name="snapshotId"/>'s source as
    /// <paramref name="path"/>, at the plan of that source.</summary>
    /// <param name="changes">For a path in the source: its name and, when
    /// given, its permissions (0444 octal is 292), as the other computer has them.</param>
    public static async Task MakeAsync(ResticRig rig, string snapshotId, string path, IReadOnlyDictionary<string, (string Name, int? Mode)> changes)
    {
        async Task<JsonNode> Cat(string what, string id) => JsonNode.Parse((await rig.ResticAsync("cat", what, id, "--quiet")).Output)!;
        var master = await Cat("masterkey", "");
        var encrypt = Convert.FromBase64String((string)master["encrypt"]!);
        var macK = Convert.FromBase64String((string)master["mac"]!["k"]!);
        var macR = Convert.FromBase64String((string)master["mac"]!["r"]!);
        var trees = new List<(byte[] Id, byte[] Plain)>();
        string Store(JsonArray nodes)
        {
            // restic keeps a tree's names in order, in Go's quoted form.
            var sorted = new JsonArray(nodes.Select(n => n!.DeepClone()).OrderBy(n => (string)n["name"]!, StringComparer.Ordinal).ToArray());
            foreach (var node in sorted) node!["name"] = ((string)node["name"]!).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
            var plain = Encoding.UTF8.GetBytes(new JsonObject { ["nodes"] = sorted }.ToJsonString() + "\n");
            var id = SHA256.HashData(plain);
            if (!trees.Any(t => t.Id.AsSpan().SequenceEqual(id))) trees.Add((id, plain));
            return Convert.ToHexStringLower(id);
        }
        async Task<string> Change(string reference, string folder)
        {
            var nodes = (JsonArray)(await Cat("tree", reference))["nodes"]!;
            foreach (var node in nodes)
            {
                var at = folder + (string)node!["name"]!;
                // What only Windows writes.
                (node as JsonObject)!.Remove("generic_attributes");
                if (node["subtree"] is { } subtree) node["subtree"] = await Change(snapshotId + ":" + SourceIn(rig) + "/" + at, at + "/");
                if (!changes.TryGetValue(at, out var change)) continue;
                node["name"] = change.Name;
                if (change.Mode is { } mode) node["mode"] = ((long)node["mode"]! & ~511L) | (uint)mode;
            }
            return Store(nodes);
        }
        var top = await Change(snapshotId + ":" + SourceIn(rig), "");
        foreach (var name in path.Trim('/').Split('/').Reverse())
            top = Store([new JsonObject { ["name"] = name, ["type"] = "dir", ["mode"] = 2147484141, ["mtime"] = "2026-01-02T03:04:05Z",
                ["atime"] = "2026-01-02T03:04:05Z", ["ctime"] = "2026-01-02T03:04:05Z", ["uid"] = 501, ["gid"] = 20, ["subtree"] = top }]);
        var snapshot = await Cat("snapshot", snapshotId);
        snapshot["tree"] = top;
        snapshot["paths"] = new JsonArray(path);
        snapshot["time"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        snapshot["tags"] = new JsonArray("plan:" + ResticEngine.MakePlanId(rig.Backup, path, rig.Destination, "default"), "created-by:" + ResticEngine.InstanceTag);
        (snapshot as JsonObject)!.Remove("parent");

        byte[] Sealed(byte[] plain) => Seal(plain, encrypt, macK, macR);
        using var pack = new MemoryStream();
        using var header = new MemoryStream();
        foreach (var (id, plain) in trees)
        {
            var blob = Sealed(plain);
            pack.Write(blob);
            header.WriteByte(1); // a tree, not compressed
            header.Write(Little(blob.Length));
            header.Write(id);
        }
        var end = Sealed(header.ToArray());
        pack.Write(end);
        pack.Write(Little(end.Length));
        var repository = rig.Repository.Uri;
        var name2 = Convert.ToHexStringLower(SHA256.HashData(pack.ToArray()));
        Directory.CreateDirectory(Path.Combine(repository, "data", name2[..2]));
        File.WriteAllBytes(Path.Combine(repository, "data", name2[..2], name2), pack.ToArray());
        await rig.ResticAsync("repair", "index");
        var saved = Sealed(Encoding.UTF8.GetBytes(snapshot.ToJsonString()));
        File.WriteAllBytes(Path.Combine(repository, "snapshots", Convert.ToHexStringLower(SHA256.HashData(saved))), saved);
    }

    private static string SourceIn(ResticRig rig) => "/" + ResticEngine.SourcePathToSnapshotPrefix(rig.Source);

    private static byte[] Little(int value) { var bytes = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(bytes, value); return bytes; }

    /// <summary>restic's encryption: AES-256 in counter mode, then Poly1305-AES.</summary>
    private static byte[] Seal(byte[] plain, byte[] key, byte[] macK, byte[] macR)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var text = new byte[plain.Length];
        using (var aes = Aes.Create())
        {
            aes.Key = key;
            var counter = (byte[])nonce.Clone();
            for (var at = 0; at < plain.Length; at += 16)
            {
                var stream = aes.EncryptEcb(counter, PaddingMode.None);
                for (var i = 0; i < 16 && at + i < plain.Length; i++) text[at + i] = (byte)(plain[at + i] ^ stream[i]);
                for (var i = 15; i >= 0 && ++counter[i] == 0; i--) { }
            }
        }
        byte[] s;
        using (var aes = Aes.Create()) { aes.Key = macK; s = aes.EncryptEcb(nonce, PaddingMode.None); }
        var r = (byte[])macR.Clone();
        foreach (var i in new[] { 3, 7, 11, 15 }) r[i] &= 15;
        foreach (var i in new[] { 4, 8, 12 }) r[i] &= 252;
        BigInteger p = (BigInteger.One << 130) - 5, sum = 0, factor = new(r, isUnsigned: true);
        for (var at = 0; at < text.Length; at += 16)
        {
            var block = new byte[Math.Min(16, text.Length - at) + 1];
            Array.Copy(text, at, block, 0, block.Length - 1);
            block[^1] = 1;
            sum = (sum + new BigInteger(block, isUnsigned: true)) * factor % p;
        }
        sum = (sum + new BigInteger(s, isUnsigned: true)) % (BigInteger.One << 128);
        var mac = new byte[16];
        sum.ToByteArray(isUnsigned: true).CopyTo(mac, 0);
        return [.. nonce, .. text, .. mac];
    }
}
