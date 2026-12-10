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

    /// <summary>
    /// One item essence row (weapon/armor/decoration/medicine/material/stone/…)
    /// reduced to the fields needed to describe the item in game UI.
    /// </summary>
    public sealed class ElementItemEntry
    {
        public int Id { get; set; }
        public int TableIndex { get; set; }
        public string Name { get; set; } = string.Empty;
        public int MajorTypeId { get; set; }
        public int SubTypeId { get; set; }
        public int Level { get; set; }
        public int RequireLevel { get; set; }
        public int EquipLocation { get; set; }
        public int DamageMin { get; set; }
        public int DamageMax { get; set; }
        public int MagicDamageMin { get; set; }
        public int MagicDamageMax { get; set; }
        public int DefenceMin { get; set; }
        public int DefenceMax { get; set; }
        public int[] MagicDefences { get; set; } = new int[5];
        public int HpAddTotal { get; set; }
        public int HpAddTime { get; set; }
        public int MpAddTotal { get; set; }
        public int MpAddTime { get; set; }
        public int CoolTimeMs { get; set; }
        public int DurationSeconds { get; set; }
        public float CameraScale { get; set; }
        public int NumMin { get; set; }
        public int NumMax { get; set; }
        public string WeaponDesc { get; set; } = string.Empty;
        public string ArmorDesc { get; set; } = string.Empty;
    }

    public sealed class ElementsDataDocument
    {
        public int Version { get; set; }
        public int Signature { get; set; }
        public uint Timestamp { get; set; }
        public List<ElementCreatureEntry> Monsters { get; } = new List<ElementCreatureEntry>();
        public List<ElementCreatureEntry> Npcs { get; } = new List<ElementCreatureEntry>();
        public List<ElementItemEntry> Items { get; } = new List<ElementItemEntry>();

        public ElementItemEntry FindItem(int id)
        {
            foreach (var item in Items)
            {
                if (item != null && item.Id == id)
                    return item;
            }
            return null;
        }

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
    /// Reads creature tables (MONSTER_ESSENCE, NPC_ESSENCE) and, for v70,
    /// item essence rows from Angelica <c>elements.data</c>. The layouts below
    /// cover the v70 file in PW146RUUnpackedAssets and the v127 layout described
    /// by PW_ClientSource (items are only extracted for v70, whose field
    /// offsets are verified). Other tables are skipped by their fixed record
    /// sizes, following elementdataman::load_data and the sELedit table order.
    /// </summary>
    public sealed class ElementsDataParser
    {
        private const int MonsterTableIndex = 38;
        private const int NpcTableIndex = 57;
        private const int SkilltomeTableIndex = 20;
        private const int ConversationTableIndex = 58;
        private const int FacepillTableIndex = 89;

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

            var lastTable = document.Version == 70 ? FacepillTableIndex : NpcTableIndex;
            for (var table = 0; table <= lastTable; table++)
            {
                if (table == SkilltomeTableIndex)
                    SkipExporterBlock(reader);
                if (table == ConversationTableIndex)
                {
                    SkipConversation(reader, bytes);
                    continue;
                }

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
                else if (document.Version == 70 && IsItemTable(table))
                    ReadItems(reader, document, table, (int)count, recordSize);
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

        private static void SkipConversation(BinaryDataReader reader, byte[] bytes)
        {
            // TALK_PROC payload length is derived from the 'facedata\' marker
            // position by the sELedit format (marker index - start - 72).
            var marker = new byte[] { (byte)'f', (byte)'a', (byte)'c', (byte)'e', (byte)'d', (byte)'a', (byte)'t', (byte)'a', (byte)'\\' };
            var start = reader.Position;
            var found = -1;
            for (var i = start; i + marker.Length <= bytes.Length; i++)
            {
                var matched = true;
                for (var j = 0; j < marker.Length; j++)
                {
                    if (bytes[i + j] != marker[j])
                    {
                        matched = false;
                        break;
                    }
                }
                if (matched)
                {
                    found = i;
                    break;
                }
            }

            if (found < 0)
                throw new InvalidDataException("elements.data: conversation marker not found.");
            var length = found - start - 72;
            if (length < 0)
                throw new InvalidDataException("elements.data: negative conversation block length.");
            reader.Skip(length);
        }

        private static bool IsItemTable(int table)
        {
            return table == 3 || table == 6 || table == 9 || table == 12 || table == 15 ||
                table == 27 || table == 33 || table == 35 || table == 74 || table == FacepillTableIndex;
        }

        private static int ItemNameOffset(int table)
        {
            switch (table)
            {
                case 27:
                case 74:
                    return 4;
                case 33:
                case 35:
                    return 8;
                default:
                    return 12;
            }
        }

        private void ReadItems(
            BinaryDataReader reader,
            ElementsDataDocument document,
            int table,
            int count,
            int recordSize)
        {
            for (var i = 0; i < count; i++)
            {
                var start = reader.Position;
                var entry = new ElementItemEntry
                {
                    TableIndex = table,
                    Id = ReadInt32At(reader, start),
                    Name = ReadWideAt(reader, start + ItemNameOffset(table), 64)
                };

                switch (table)
                {
                    case 3: // WEAPON_ESSENCE
                        entry.MajorTypeId = ReadInt32At(reader, start + 4);
                        entry.SubTypeId = ReadInt32At(reader, start + 8);
                        entry.RequireLevel = ReadInt32At(reader, start + 612);
                        entry.Level = ReadInt32At(reader, start + 620);
                        entry.DamageMin = ReadInt32At(reader, start + 628);
                        entry.DamageMax = ReadInt32At(reader, start + 636);
                        entry.MagicDamageMin = ReadInt32At(reader, start + 640);
                        entry.MagicDamageMax = ReadInt32At(reader, start + 648);
                        break;
                    case 6: // ARMOR_ESSENCE
                        entry.MajorTypeId = ReadInt32At(reader, start + 4);
                        entry.SubTypeId = ReadInt32At(reader, start + 8);
                        entry.EquipLocation = ReadInt32At(reader, start + 364);
                        entry.Level = ReadInt32At(reader, start + 368);
                        entry.RequireLevel = ReadInt32At(reader, start + 392);
                        entry.DefenceMin = ReadInt32At(reader, start + 404);
                        entry.DefenceMax = ReadInt32At(reader, start + 408);
                        for (var m = 0; m < 5; m++)
                            entry.MagicDefences[m] = ReadInt32At(reader, start + 412 + m * 8);
                        break;
                    case 9: // DECORATION_ESSENCE
                        entry.MajorTypeId = ReadInt32At(reader, start + 4);
                        entry.SubTypeId = ReadInt32At(reader, start + 8);
                        entry.Level = ReadInt32At(reader, start + 460);
                        entry.RequireLevel = ReadInt32At(reader, start + 484);
                        entry.DamageMin = ReadInt32At(reader, start + 496);
                        entry.DamageMax = ReadInt32At(reader, start + 500);
                        entry.MagicDamageMin = ReadInt32At(reader, start + 504);
                        entry.MagicDamageMax = ReadInt32At(reader, start + 508);
                        entry.DefenceMin = ReadInt32At(reader, start + 512);
                        entry.DefenceMax = ReadInt32At(reader, start + 516);
                        for (var m = 0; m < 5; m++)
                            entry.MagicDefences[m] = ReadInt32At(reader, start + 520 + m * 8);
                        break;
                    case 12: // MEDICINE_ESSENCE
                        entry.RequireLevel = ReadInt32At(reader, start + 332);
                        entry.CoolTimeMs = ReadInt32At(reader, start + 336);
                        entry.HpAddTotal = ReadInt32At(reader, start + 340);
                        entry.HpAddTime = ReadInt32At(reader, start + 344);
                        entry.MpAddTotal = ReadInt32At(reader, start + 348);
                        entry.MpAddTime = ReadInt32At(reader, start + 352);
                        break;
                    case 15: // MATERIAL_ESSENCE
                        entry.MajorTypeId = ReadInt32At(reader, start + 4);
                        entry.SubTypeId = ReadInt32At(reader, start + 8);
                        break;
                    case 27: // ELEMENT_ESSENCE
                        entry.Level = ReadInt32At(reader, start + 324);
                        break;
                    case 33: // QUIVER_ESSENCE
                        entry.SubTypeId = ReadInt32At(reader, start + 4);
                        entry.NumMin = ReadInt32At(reader, start + 332);
                        entry.NumMax = ReadInt32At(reader, start + 336);
                        break;
                    case 35: // STONE_ESSENCE
                        entry.SubTypeId = ReadInt32At(reader, start + 4);
                        entry.WeaponDesc = ReadWideAt(reader, start + 360, 32);
                        entry.ArmorDesc = ReadWideAt(reader, start + 392, 32);
                        break;
                    case FacepillTableIndex: // FACEPILL_ESSENCE
                        entry.MajorTypeId = ReadInt32At(reader, start + 4);
                        entry.SubTypeId = ReadInt32At(reader, start + 8);
                        entry.DurationSeconds = ReadInt32At(reader, start + 332);
                        entry.CameraScale = ReadSingleAt(reader, start + 336);
                        break;
                }

                reader.Seek(start + recordSize);
                document.Items.Add(entry);
            }
        }

        private static int ReadInt32At(BinaryDataReader reader, int offset)
        {
            reader.Seek(offset);
            return reader.ReadInt32LittleEndian();
        }

        private static float ReadSingleAt(BinaryDataReader reader, int offset)
        {
            reader.Seek(offset);
            return reader.ReadSingleLittleEndian();
        }

        private string ReadWideAt(BinaryDataReader reader, int offset, int byteCount)
        {
            reader.Seek(offset);
            return ReadWideFixedString(reader, byteCount);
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
                    460, 328, 72, 68, 1228, 72, 68, 872,
                    0, 480, 348, 196, 336, 472, 340, 208, 204, 68,
                    68, 416, 196, 160, 636, 552, 504, 344, 340, 668,
                    68, 468, 72, 68, 72, 444, 68, 68, 488, 68, 68, 2924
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
