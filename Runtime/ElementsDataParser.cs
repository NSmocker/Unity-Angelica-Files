using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SilverEcho.ForsakenWorld
{
    public enum ElementCreatureKind
    {
        Monster = 0,
        Npc = 1
    }

    /// <summary>
    /// One MONSTER_ESSENCE or NPC_ESSENCE row reduced to the fields needed to
    /// find a creature by name and import its ECM prefab.
    /// </summary>
    public sealed class ElementCreatureEntry
    {
        public int Id { get; set; }
        public ElementCreatureKind Kind { get; set; }
        public string Name { get; set; } = string.Empty;
        public string FileModel { get; set; } = string.Empty;
        public int TypeId { get; set; }
        public int Level { get; set; }
        public int ShowLevel { get; set; }

        public string Label =>
            Kind + " #" + Id + " - " + (string.IsNullOrWhiteSpace(Name) ? "(unnamed)" : Name);
    }

    public sealed class ElementsDataDocument
    {
        public int Version { get; set; }
        public int Signature { get; set; }
        public uint Timestamp { get; set; }
        public List<ElementCreatureEntry> Monsters { get; } = new List<ElementCreatureEntry>();
        public List<ElementCreatureEntry> Npcs { get; } = new List<ElementCreatureEntry>();

        public IEnumerable<ElementCreatureEntry> Creatures
        {
            get
            {
                foreach (var monster in Monsters)
                    yield return monster;
                foreach (var npc in Npcs)
                    yield return npc;
            }
        }

        /// <summary>
        /// Searches monsters and NPCs by exact ID, exact/partial name and model
        /// path. Exact matches sort first, then kind and ID.
        /// </summary>
        public List<ElementCreatureEntry> FindCreatures(
            string query,
            ElementCreatureKind? kind = null)
        {
            var normalizedQuery = (query ?? string.Empty).Trim();
            var scored = new List<KeyValuePair<int, ElementCreatureEntry>>();
            int numericId;
            var hasNumericId = int.TryParse(normalizedQuery, out numericId);

            foreach (var entry in Creatures)
            {
                if (entry == null)
                    continue;
                if (kind.HasValue && entry.Kind != kind.Value)
                    continue;

                var score = Score(entry, normalizedQuery, hasNumericId, numericId);
                if (score >= 0)
                    scored.Add(new KeyValuePair<int, ElementCreatureEntry>(score, entry));
            }

            scored.Sort((a, b) =>
            {
                var byScore = a.Key.CompareTo(b.Key);
                if (byScore != 0)
                    return byScore;
                var byKind = a.Value.Kind.CompareTo(b.Value.Kind);
                if (byKind != 0)
                    return byKind;
                var byId = a.Value.Id.CompareTo(b.Value.Id);
                if (byId != 0)
                    return byId;
                return string.Compare(
                    a.Value.Name ?? string.Empty,
                    b.Value.Name ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase);
            });

            var result = new List<ElementCreatureEntry>(scored.Count);
            foreach (var item in scored)
                result.Add(item.Value);
            return result;
        }

        private static int Score(
            ElementCreatureEntry entry,
            string query,
            bool hasNumericId,
            int numericId)
        {
            if (query.Length == 0)
                return 0;
            if (hasNumericId && entry.Id == numericId)
                return 0;

            var name = entry.Name ?? string.Empty;
            if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase))
                return 1;
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                return 2;
            if (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return 3;

            var kindName = entry.Kind == ElementCreatureKind.Monster ? "monster" : "npc";
            if (string.Equals(kindName, query, StringComparison.OrdinalIgnoreCase))
                return 4;

            var fileModel = entry.FileModel ?? string.Empty;
            if (fileModel.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return 5;

            return -1;
        }
    }

    /// <summary>
    /// Reads the creature tables (MONSTER_ESSENCE and NPC_ESSENCE) from
    /// Angelica <c>elements.data</c>. The layouts below cover the v70 file in
    /// PW146RUUnpackedAssets and the v127 layout described by PW_ClientSource.
    /// Other tables are skipped by their fixed record sizes, following
    /// elementdataman::load_data and the sELedit table order.
    /// </summary>
    public sealed class ElementsDataParser
    {
        private const int MonsterTableIndex = 38;
        private const int NpcTableIndex = 57;
        private const int SkilltomeTableIndex = 20;

        private readonly GfxTextDecoder textDecoder;

        public ElementsDataParser(GfxTextDecoder textDecoder = null)
        {
            this.textDecoder = textDecoder ?? new GfxTextDecoder();
        }

        public ElementsDataDocument Parse(byte[] bytes)
        {
            if (bytes == null)
                throw new ArgumentNullException(nameof(bytes));
            if (bytes.Length < 8)
                throw new InvalidDataException("elements.data: truncated header.");

            var reader = new BinaryDataReader(bytes, "elements.data");
            var document = new ElementsDataDocument
            {
                Version = reader.ReadUInt16LittleEndian(),
                Signature = reader.ReadUInt16LittleEndian(),
                Timestamp = reader.ReadUInt32LittleEndian()
            };

            var sizes = TableSizesForVersion(document.Version);
            if (sizes == null)
            {
                throw new InvalidDataException(
                    "elements.data: unsupported version " + document.Version +
                    " (supported: 70, 127).");
            }

            for (var table = 0; table <= NpcTableIndex; table++)
            {
                if (table == SkilltomeTableIndex)
                    SkipExporterBlock(reader);

                var count = reader.ReadUInt32LittleEndian();
                if (count > int.MaxValue)
                {
                    throw new InvalidDataException(
                        "elements.data: table " + table + " has an implausible count " + count + ".");
                }

                var recordSize = sizes[table];
                var payloadBytes = (long)count * recordSize;
                if (payloadBytes > reader.Remaining)
                {
                    throw new InvalidDataException(
                        "elements.data: table " + table + " (" + count + " x " + recordSize +
                        " bytes) exceeds the remaining file size.");
                }

                if (table == MonsterTableIndex)
                    ReadMonsters(reader, document, (int)count, recordSize);
                else if (table == NpcTableIndex)
                    ReadNpcs(reader, document, (int)count, recordSize);
                else if (payloadBytes > 0)
                    reader.Skip((int)payloadBytes);
            }

            return document;
        }

        private static void SkipExporterBlock(BinaryDataReader reader)
        {
            // elementdataman skips "<tag><len><computer name><tail>" before SKILLTOME_SUB_TYPE.
            reader.ReadUInt32LittleEndian();
            var length = reader.ReadInt32LittleEndian();
            if (length < 0)
                throw new InvalidDataException("elements.data: negative exporter block length.");
            reader.Skip(length);
            reader.ReadUInt32LittleEndian();
        }

        private void ReadMonsters(
            BinaryDataReader reader,
            ElementsDataDocument document,
            int count,
            int recordSize)
        {
            for (var i = 0; i < count; i++)
            {
                var entry = new ElementCreatureEntry
                {
                    Kind = ElementCreatureKind.Monster,
                    Id = unchecked((int)reader.ReadUInt32LittleEndian()),
                    TypeId = reader.ReadInt32LittleEndian(),
                    Name = ReadWideFixedString(reader, 64)
                };
                reader.Skip(32 + 32); // prop, desc
                reader.Skip(4 + 4); // faction, monster_faction
                entry.FileModel = ReadGbkFixedString(reader, 128);
                reader.Skip(544 - 272); // up to MONSTER_ESSENCE::level
                entry.Level = reader.ReadInt32LittleEndian();
                entry.ShowLevel = reader.ReadInt32LittleEndian();

                var consumed = 552;
                if (recordSize > consumed)
                    reader.Skip(recordSize - consumed);
                document.Monsters.Add(entry);
            }
        }

        private void ReadNpcs(
            BinaryDataReader reader,
            ElementsDataDocument document,
            int count,
            int recordSize)
        {
            for (var i = 0; i < count; i++)
            {
                var entry = new ElementCreatureEntry
                {
                    Kind = ElementCreatureKind.Npc,
                    Id = unchecked((int)reader.ReadUInt32LittleEndian()),
                    Name = ReadWideFixedString(reader, 64),
                    TypeId = reader.ReadInt32LittleEndian()
                };
                reader.Skip(4 + 4); // refresh_time, attack_rule
                entry.FileModel = ReadGbkFixedString(reader, 128);

                var consumed = 208;
                if (recordSize > consumed)
                    reader.Skip(recordSize - consumed);
                document.Npcs.Add(entry);
            }
        }

        private static string ReadWideFixedString(BinaryDataReader reader, int byteCount)
        {
            var bytes = reader.ReadBytes(byteCount);
            var length = bytes.Length;
            for (var i = 0; i + 1 < bytes.Length; i += 2)
            {
                if (bytes[i] == 0 && bytes[i + 1] == 0)
                {
                    length = i;
                    break;
                }
            }

            if ((length & 1) != 0)
                length--;
            return Encoding.Unicode.GetString(bytes, 0, length).Trim();
        }

        private string ReadGbkFixedString(BinaryDataReader reader, int byteCount)
        {
            var bytes = reader.ReadBytes(byteCount);
            var terminator = Array.IndexOf(bytes, (byte)0);
            var length = terminator < 0 ? bytes.Length : terminator;
            return textDecoder.DecodeGbk(Copy(bytes, length)).Trim();
        }

        private static byte[] Copy(byte[] bytes, int length)
        {
            if (length == bytes.Length)
                return bytes;
            var copy = new byte[length];
            Buffer.BlockCopy(bytes, 0, copy, 0, length);
            return copy;
        }

        private static int[] TableSizesForVersion(int version)
        {
            int[] sizes = null;
            if (version == 70)
            {
                sizes = new[]
                {
                    84, 68, 356, 1420, 68, 72, 1128, 68, 72, 1168,
                    68, 68, 376, 68, 68, 368, 68, 364, 68, 624,
                    68, 348, 524, 488, 348, 348, 352, 348, 208, 888,
                    68, 892, 68, 340, 68, 436, 84, 196, 1556, 72,
                    3368, 72, 72, 200, 200, 1092, 1120, 644, 584, 72,
                    460, 328, 72, 68, 1228, 72, 68, 872
                };
            }
            else if (version == 127)
            {
                sizes = new[]
                {
                    84, 68, 356, 1424, 68, 72, 1132, 68, 72, 1172,
                    68, 68, 376, 68, 68, 368, 68, 364, 68, 624,
                    68, 348, 776, 488, 348, 348, 352, 348, 208, 888,
                    68, 892, 68, 340, 68, 436, 84, 196, 1664, 72,
                    3368, 72, 72, 200, 200, 1092, 1124, 644, 1096, 72,
                    460, 328, 72, 68, 1228, 72, 68, 876
                };
            }

            return sizes;
        }
    }
}
