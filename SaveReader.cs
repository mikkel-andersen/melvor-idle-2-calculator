using System.IO.Compression;
using System.Text;

namespace MelvorCalc;

/// <summary>
/// Reads a Melvor Idle 2 .sav file. The file is one Brotli stream; inside is a
/// binary layout written by .NET's BinaryWriter (7-bit length-prefixed strings,
/// little-endian numbers):
///   header: u32 version, 16-byte guid, name, save name, DateTime(ToBinary),
///           activity, icon, location, icon, u32, i64 gold, i64
///   u32 componentCount, then per component: name, u32 byteSize, blob
///   component blob: u32 fieldCount, then per field: name, u32 byteSize, blob
/// Only the parts the calculator needs are interpreted; everything else is skipped by size.
/// </summary>
public static class SaveReader
{
    // Real saves decompress to well under a megabyte; anything this large is corrupt or hostile.
    const int MaxDecompressedBytes = 64 * 1024 * 1024;

    public static byte[] Decompress(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var br = new BrotliStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = br.Read(buf, 0, buf.Length)) > 0)
        {
            if (ms.Length + n > MaxDecompressedBytes) throw new InvalidDataException("Save is too large after decompression.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    public static Dictionary<string, object?> Parse(byte[] d)
    {
        var r = new Reader(d);
        var result = new Dictionary<string, object?>();

        var header = new Dictionary<string, object?>();
        header["version"] = r.U32();
        r.Pos += 16; // save guid
        header["characterName"] = r.Str();
        header["saveName"] = r.Str();
        try { header["savedAt"] = DateTime.FromBinary(r.I64()).ToUniversalTime().ToString("o"); } catch { header["savedAt"] = null; }
        header["activity"] = r.Str(); r.Str();
        header["location"] = r.Str(); r.Str();
        header["headerLevel"] = r.U32();
        header["gold"] = r.I64();
        header["headerUnknown"] = r.I64();
        result["header"] = header;

        var skills = new List<Dictionary<string, object?>>();
        var statistics = new Dictionary<string, object?>();
        var wallet = new Dictionary<string, double>();
        var techniques = new Dictionary<string, double>();
        var bonus = new BonusState();
        var components = new List<string>();

        // A few flag bytes follow (one in version 33); find the component count by
        // looking for a sane count followed by a "MelvorBase:" component name.
        int start = r.Pos;
        for (int k = 0; k < 16; k++)
        {
            int at = start + k;
            uint c = BitConverter.ToUInt32(d, at);
            if (c is > 0 and < 1000 && d[at + 4] is > 11 and < 128 &&
                Encoding.ASCII.GetString(d, at + 5, 11) == "MelvorBase:") { r.Pos = at; break; }
        }
        uint count = r.U32();
        for (int i = 0; i < count && r.Pos < d.Length; i++)
        {
            string comp = Short(r.Str());
            int end = r.End(d.Length);
            components.Add(comp);
            try
            {
                var fr = new Reader(d) { Pos = r.Pos };
                uint nf = fr.U32();
                double? xp = null;
                for (int f = 0; f < nf && fr.Pos < end; f++)
                {
                    string field = fr.Str();
                    int fend = fr.End(end);
                    int fsize = fend - fr.Pos;
                    if (field == "Experience" && fsize == 8) xp = BitConverter.ToDouble(d, fr.Pos);
                    else if (field == "Statistics") statistics[comp] = ParseStatistics(d, fr.Pos, fend);
                    else if (field == "Wallet") ParseWallet(d, fr.Pos, fend, wallet);
                    else if (field == "Techniques") ParseTechniques(d, fr.Pos, fend, techniques);
                    else TryParseBonusField(d, comp, field, fr.Pos, fend, bonus);
                    fr.Pos = fend;
                }
                if (xp != null) skills.Add(new() { ["id"] = comp, ["xp"] = xp });
            }
            catch { /* unknown layout: skip the component */ }
            r.Pos = end;
        }

        result["skills"] = skills;
        result["statistics"] = statistics;
        result["wallet"] = wallet;
        result["techniques"] = techniques;
        result["bonusState"] = new Dictionary<string, object?>
        {
            ["toolbelt"] = bonus.Toolbelt, ["equipment"] = bonus.Equipment, ["mastery"] = bonus.Mastery,
            ["pets"] = bonus.Pets, ["shop"] = bonus.Shop, ["astrology"] = bonus.Astrology, ["bonfire"] = bonus.Bonfire,
            ["bank"] = bonus.Bank,
            ["combat"] = bonus.Combat,
        };
        result["components"] = components;
        return result;
    }

    // Statistics: u32 n, (name, u32 size, double)*  then until the end:
    // u32 n, (name, u32 size, map)*  where map = u32 c, (double value, name key)*
    static Dictionary<string, object?> ParseStatistics(byte[] d, int pos, int end)
    {
        var r = new Reader(d) { Pos = pos };
        var scalars = new Dictionary<string, double>();
        var maps = new Dictionary<string, Dictionary<string, double>>();
        uint ns = r.U32();
        for (int i = 0; i < ns && r.Pos < end; i++)
        {
            string name = Short(r.Str());
            int send = r.End(end);
            if (send - r.Pos == 8) scalars[name] = BitConverter.ToDouble(d, r.Pos);
            r.Pos = send;
        }
        while (r.Pos + 4 <= end)
        {
            uint ng = r.U32();
            for (int g = 0; g < ng && r.Pos < end; g++)
            {
                string name = Short(r.Str());
                int mend = r.End(end);
                var map = new Dictionary<string, double>();
                try
                {
                    var mr = new Reader(d) { Pos = r.Pos };
                    uint c = mr.U32();
                    for (int k = 0; k < c && mr.Pos < mend; k++)
                    {
                        double v = BitConverter.ToDouble(d, mr.Pos); mr.Pos += 8;
                        map[Short(mr.Str())] = v;
                    }
                }
                catch { }
                maps[name] = map;
                r.Pos = mend;
            }
        }
        return new() { ["scalars"] = scalars, ["maps"] = maps };
    }

    // Wallet: u32 n, (i64 amount, name)*
    static void ParseWallet(byte[] d, int pos, int end, Dictionary<string, double> wallet)
    {
        var r = new Reader(d) { Pos = pos };
        uint n = r.U32();
        for (int i = 0; i < n && r.Pos < end; i++)
        {
            long v = r.I64();
            wallet[Short(r.Str())] = v;
        }
    }

    // What the planner needs to work out your bonuses. Each part is read on its own; a layout
    // we don't recognise leaves that part empty instead of failing the whole save.
    sealed class BonusState
    {
        public Dictionary<string, List<string>> Toolbelt = new();      // skill -> equipped tool items
        public List<string> Equipment = new();                          // combat gear items
        public Dictionary<string, List<object>> Mastery = new();        // skill -> task states
        public List<string> Pets = new();                               // unlocked pets
        public Dictionary<string, double> Shop = new();                 // purchase -> count
        public List<string> Astrology = new();                          // ids found in the astrology action (unlocked nodes among them)
        public Dictionary<string, object?>? Bonfire;                    // { id, active }
        public Dictionary<string, double> Bank = new();                 // item -> quantity
        public Dictionary<string, List<string>> Combat = new();         // combat setup fields -> ids in them
    }

    static void TryParseBonusField(byte[] d, string comp, string field, int pos, int end, BonusState b)
    {
        try
        {
            var r = new Reader(d) { Pos = pos };
            switch (field)
            {
                // i32 n, (slot id, region { i32 quantity, bool equipped, [item id] })*
                case "Toolbelt":
                {
                    var items = new List<string>();
                    uint n = r.U32();
                    for (int i = 0; i < n && r.Pos < end; i++)
                    {
                        r.Str();
                        int rend = r.End(end);
                        r.Pos += 4;
                        if (d[r.Pos++] != 0) items.Add(Short(r.Str()));
                        r.Pos = rend;
                    }
                    if (comp == "Combat") b.Toolbelt["Combat"] = items; else b.Toolbelt[comp] = items;
                    break;
                }
                // i32 n, (slot id, region { i32 quantity, bool occupied, bool has item, [item id] })*
                case "Equipment" when comp == "Combat":
                {
                    uint n = r.U32();
                    for (int i = 0; i < n && r.Pos < end; i++)
                    {
                        r.Str();
                        int rend = r.End(end);
                        r.Pos += 5;
                        if (d[r.Pos++] != 0) b.Equipment.Add(Short(r.Str()));
                        r.Pos = rend;
                    }
                    break;
                }
                // bool, [category id], i32 n, (task id, region { bool has goal, [goal id, region { f64 progress, bool complete, bool active }], bool trigger met })*
                case "MasteryGuild":
                {
                    var tasks = new List<object>();
                    if (d[r.Pos++] != 0) r.Str();
                    uint n = r.U32();
                    for (int i = 0; i < n && r.Pos < end; i++)
                    {
                        string id = Short(r.Str());
                        int rend = r.End(end);
                        bool? goalDone = null; double progress = 0;
                        if (d[r.Pos++] != 0)
                        {
                            r.Str();
                            int gend = r.End(rend);
                            progress = BitConverter.ToDouble(d, r.Pos);
                            goalDone = d[r.Pos + 8] != 0;
                            r.Pos = gend;
                        }
                        bool trigger = r.Pos < rend && d[r.Pos] != 0;
                        tasks.Add(new { id, goal = goalDone, progress, trigger });
                        r.Pos = rend;
                    }
                    b.Mastery[comp] = tasks;
                    break;
                }
                // i32 n, (pet id, region { bool unlocked, ... })*
                case "Pets":
                {
                    uint n = r.U32();
                    for (int i = 0; i < n && r.Pos < end; i++)
                    {
                        string id = Short(r.Str());
                        int rend = r.End(end);
                        if (d[r.Pos] != 0) b.Pets.Add(id);
                        r.Pos = rend;
                    }
                    break;
                }
                // a few settings, then (purchase id, i32 count)* : read the pairs from the first id on
                case "Shop" when comp == "Shop":
                {
                    int at = FindNamespacedString(d, pos, end);
                    if (at < 0) break;
                    r.Pos = at;
                    while (r.Pos < end)
                    {
                        string id = Short(r.Str());
                        b.Shop[id] = r.U32();
                    }
                    break;
                }
                case "Action" when comp == "Astrology":
                {
                    for (int at = FindNamespacedString(d, pos, end); at >= 0; at = FindNamespacedString(d, at + 1, end))
                    {
                        var sr = new Reader(d) { Pos = at };
                        b.Astrology.Add(Short(sr.Str()));
                    }
                    break;
                }
                // a header, then the stacks back to back: item id, i32 quantity, a flag byte.
                // The bank tabs follow in another layout, so stop at the first entry not followed by another id.
                case "Inventory" when comp == "Bank":
                {
                    int at = FindNamespacedString(d, pos, end);
                    if (at < 0) break;
                    r.Pos = at;
                    while (r.Pos < end)
                    {
                        string id = Short(r.Str());
                        if (r.Pos + 6 > end) break;
                        int q = BitConverter.ToInt32(d, r.Pos); r.Pos += 6;   // quantity, then two bytes of flags
                        bool last = r.Pos >= end, more = !last && FindNamespacedString(d, r.Pos, Math.Min(end, r.Pos + 128)) == r.Pos;
                        if (!last && !more) break;
                        if (q > 0) b.Bank[id] = b.Bank.GetValueOrDefault(id) + q;
                        if (last) break;
                    }
                    break;
                }
                // Combat setup: just the ids in each field, in order. The page picks out what it needs:
                // Player = every stance, then (weapon type, stance used with it) pairs; Food = the equipped food;
                // MagicSpells = spell book, then the selected spell if any.
                case "Player" or "Food" or "MagicSpells" when comp == "Combat":
                {
                    var ids = new List<string>();
                    for (int at = FindNamespacedString(d, pos, end); at >= 0; at = FindNamespacedString(d, r.Pos, end))
                    {
                        r.Pos = at;
                        ids.Add(Short(r.Str()));
                    }
                    b.Combat[field] = ids;
                    break;
                }
                // tick timer, bool has bonfire, [bonfire id], bool active
                case "Bonfire":
                {
                    int at = FindNamespacedString(d, pos, end);
                    if (at < 0) break;
                    r.Pos = at;
                    string id = Short(r.Str());
                    b.Bonfire = new() { ["id"] = id, ["active"] = r.Pos < end && d[r.Pos] != 0 };
                    break;
                }
            }
        }
        catch { /* unknown layout: skip */ }
    }

    // Position of the next 7-bit length prefix of a "MelvorBase:..." string (shorter than 128 bytes).
    static int FindNamespacedString(byte[] d, int from, int end)
    {
        var tag = "MelvorBase:"u8;
        for (int i = from; i + 1 + tag.Length <= end; i++)
        {
            int len = d[i];
            if (len <= tag.Length || len >= 128 || i + 1 + len > end) continue;
            if (d.AsSpan(i + 1, tag.Length).SequenceEqual(tag)) return i;
        }
        return -1;
    }

    // Agility techniques: i32 n, (technique id, u32 size, double xp)*
    static void ParseTechniques(byte[] d, int pos, int end, Dictionary<string, double> techniques)
    {
        try
        {
            var r = new Reader(d) { Pos = pos };
            uint n = r.U32();
            for (int i = 0; i < n && r.Pos < end; i++)
            {
                string id = Short(r.Str());
                int tend = r.End(end);
                if (tend - r.Pos >= 8) techniques[id] = BitConverter.ToDouble(d, r.Pos);
                r.Pos = tend;
            }
        }
        catch { /* unknown layout: leave what was read */ }
    }

    static string Short(string id) => id.StartsWith("MelvorBase:") ? id[11..] : id;

    sealed class Reader(byte[] d)
    {
        public int Pos;
        public uint U32() { var v = BitConverter.ToUInt32(d, Pos); Pos += 4; return v; }
        public long I64() { var v = BitConverter.ToInt64(d, Pos); Pos += 8; return v; }

        /// <summary>Reads a u32 byte size and returns where that block ends. The end must
        /// lie between the current position and <paramref name="limit"/>, so a bad size can
        /// never move the reader backwards (an endless loop) or past its enclosing block.</summary>
        public int End(int limit)
        {
            uint size = U32();
            if (size > (uint)(limit - Pos)) throw new InvalidDataException($"Block size {size} at {Pos} overruns its container.");
            return Pos + (int)size;
        }

        public string Str()
        {
            int len = 0, shift = 0;
            byte b;
            do
            {
                if (shift > 28) throw new InvalidDataException("String length prefix is too long.");
                b = d[Pos++]; len |= (b & 0x7F) << shift; shift += 7;
            } while ((b & 0x80) != 0);
            if (len < 0 || len > d.Length - Pos) throw new InvalidDataException($"String length {len} at {Pos} overruns the save.");
            var s = Encoding.UTF8.GetString(d, Pos, len);
            Pos += len;
            return s;
        }
    }
}
