using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;

namespace SilverEcho.ForsakenWorld.Tests
{
    public sealed class ElementsDataParserTests
    {
        [Test]
        public void ParseReadsMonsterAndNpcNamesAndModels()
        {
            var document = new ElementsDataParser(new GfxTextDecoder()).Parse(BuildFixture());

            Assert.AreEqual(70, document.Version);
            Assert.AreEqual(2, document.Monsters.Count);
            Assert.AreEqual(1, document.Npcs.Count);

            var monster = document.Monsters[0];
            Assert.AreEqual(1001, monster.Id);
            Assert.AreEqual(ElementCreatureKind.Monster, monster.Kind);
            Assert.AreEqual("Страж", monster.Name);
            Assert.AreEqual(@"Models\NPCs\guard.ecm", monster.FileModel);
            Assert.AreEqual(7, monster.TypeId);
            Assert.AreEqual(42, monster.Level);
            Assert.AreEqual(777, monster.Life);
            Assert.AreEqual(55, monster.Attack);
            Assert.AreEqual(33, monster.DamageMin);
            Assert.AreEqual(44, monster.DamageMax);

            var npc = document.Npcs[0];
            Assert.AreEqual(2001, npc.Id);
            Assert.AreEqual(ElementCreatureKind.Npc, npc.Kind);
            Assert.AreEqual("Стражник", npc.Name);
            Assert.AreEqual(@"Models\NPCs\captain.ecm", npc.FileModel);
            Assert.AreEqual(1001, npc.SrcMonsterId);
        }

        [Test]
        public void FindCreaturesMatchesNameIdAndKind()
        {
            var document = new ElementsDataParser(new GfxTextDecoder()).Parse(BuildFixture());

            var byName = document.FindCreatures("страж");
            Assert.AreEqual(3, byName.Count);
            Assert.AreEqual(ElementCreatureKind.Monster, byName[0].Kind);

            var monstersOnly = document.FindCreatures("страж", ElementCreatureKind.Monster);
            Assert.AreEqual(2, monstersOnly.Count);

            var byId = document.FindCreatures("2001");
            Assert.AreEqual(1, byId.Count);
            Assert.AreEqual(ElementCreatureKind.Npc, byId[0].Kind);
            Assert.AreEqual(2001, byId[0].Id);
        }

        [Test]
        public void ParseReadsItemEssenceFieldsAndTableDirectory()
        {
            var document = new ElementsDataParser(new GfxTextDecoder()).Parse(BuildFixture(withItems: true));

            Assert.AreEqual(2, document.Items.Count);
            var weapon = document.FindItems("3001").Single();
            Assert.AreEqual(3, weapon.TableIndex);
            Assert.AreEqual("Тестовый клинок", weapon.Name);
            Assert.AreEqual(@"Models\weapon.ecm", weapon.FileModel);
            Assert.AreEqual(@"icons\sword.dds", weapon.FileIcon);
            Assert.AreEqual(10, weapon.RequireLevel);
            Assert.AreEqual(5, weapon.Level);
            Assert.AreEqual(11, weapon.DamageMin);
            Assert.AreEqual(22, weapon.DamageMax);
            Assert.AreEqual(3, weapon.MagicDamageMin);
            Assert.AreEqual(4, weapon.MagicDamageMax);
            Assert.AreEqual(12345, weapon.Price);
            Assert.AreEqual(999, weapon.ShopPrice);
            Assert.AreEqual(7, weapon.PileNumMax);

            var medicine = document.FindItems("potion.dds").Single();
            Assert.AreEqual(12, medicine.TableIndex);
            Assert.AreEqual("Зелье", medicine.Name);
            Assert.AreEqual(3, medicine.RequireLevel);
            Assert.AreEqual(1500, medicine.CoolTimeMs);
            Assert.AreEqual(500, medicine.HpAddTotal);
            Assert.AreEqual(77, medicine.Price);
            Assert.AreEqual(99, medicine.PileNumMax);

            Assert.IsEmpty(document.FindItems("3001", tableIndex: 12));

            Assert.AreEqual(90, document.Tables.Count);
            Assert.AreEqual("Weapon Essence", document.Tables[3].Name);
            Assert.AreEqual(1420, document.Tables[3].RecordSize);
            Assert.AreEqual(1, document.Tables[3].Count);
            Assert.AreEqual("Monster Essence", document.Tables[38].Name);
            Assert.AreEqual(2, document.Tables[38].Count);
            Assert.AreEqual(-1, document.Tables[58].Count); // variable-size conversation table
        }

        [Test]
        public void ParseV127ReadsCreaturesAndItemsWithV127RecordSizes()
        {
            var document = new ElementsDataParser(new GfxTextDecoder()).Parse(BuildFixture(version: 127, withItems: true));

            Assert.AreEqual(127, document.Version);
            Assert.AreEqual(58, document.Tables.Count);
            Assert.AreEqual(1664, document.Tables[38].RecordSize);
            Assert.AreEqual(876, document.Tables[57].RecordSize);
            Assert.AreEqual(2, document.Monsters.Count);
            Assert.AreEqual(42, document.Monsters[0].Level);
            Assert.AreEqual(777, document.Monsters[0].Life);
            Assert.AreEqual(1, document.Npcs.Count);
            Assert.AreEqual(1001, document.Npcs[0].SrcMonsterId);

            var weapon = document.FindItems("3001").Single();
            Assert.AreEqual(1424, document.Tables[3].RecordSize);
            Assert.AreEqual(12345, weapon.Price);
            Assert.AreEqual(@"icons\sword.dds", weapon.FileIcon);
        }

        [Test]
        public void UnsupportedVersionIsRejected()
        {
            var bytes = BuildFixture(version: 999);
            Assert.Throws<InvalidDataException>(
                () => new ElementsDataParser(new GfxTextDecoder()).Parse(bytes));
        }

        [Test]
        public void GameDataIndexScansElementsDataFile()
        {
            var root = Path.Combine(Path.GetTempPath(), "fw-elements-" + Guid.NewGuid().ToString("N"));
            var dataDir = Path.Combine(root, "data");
            Directory.CreateDirectory(dataDir);
            File.WriteAllBytes(Path.Combine(dataDir, "elements.data"), BuildFixture());

            try
            {
                var index = new GameDataIndex(root);
                index.Scan();

                Assert.IsTrue(
                    index.TryResolve("data/elements.data", out var file, out var error),
                    error);
                Assert.AreEqual("elements", file.Name);
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        private static byte[] BuildFixture(int version = 70, bool withItems = false)
        {
            var bytes = new List<byte>();
            AddUInt16(bytes, version);
            AddUInt16(bytes, 0x3000);
            AddUInt32(bytes, 0x511061CF); // table-0 prefix/timestamp

            for (var table = 0; table <= 57; table++)
            {
                if (table == 20)
                {
                    AddUInt32(bytes, 0xAB000001);
                    AddInt32(bytes, 3);
                    bytes.AddRange(Encoding.ASCII.GetBytes("PC"));
                    bytes.Add(0);
                    AddUInt32(bytes, 0x511061CF);
                }

                if (table == 3 && withItems)
                {
                    AddUInt32(bytes, 1);
                    bytes.AddRange(WeaponRecord(version == 127 ? 1424 : 1420));
                }
                else if (table == 12 && withItems)
                {
                    AddUInt32(bytes, 1);
                    bytes.AddRange(MedicineRecord());
                }
                else if (table == 38)
                {
                    int size = version == 127 ? 1664 : 1556;
                    AddUInt32(bytes, 2);
                    bytes.AddRange(MonsterRecord(1001, 7, "Страж", @"Models\NPCs\guard.ecm", 42, size));
                    bytes.AddRange(MonsterRecord(1002, 8, "Страж тьмы", @"Models\NPCs\dark.ecm", 43, size));
                }
                else if (table == 57)
                {
                    AddUInt32(bytes, 1);
                    bytes.AddRange(NpcRecord(2001, "Стражник", @"Models\NPCs\captain.ecm", version == 127 ? 876 : 872));
                }
                else
                {
                    AddUInt32(bytes, 0);
                }
            }

            if (version == 70)
            {
                // Conversation table (58) is variable-size; the parser lands on
                // table 59 by locating the facedata\ marker 72 bytes ahead.
                // Layout: 8 filler bytes, table 59 count + one 480-byte record
                // with the marker at record offset 68, then zero counts 60..89.
                bytes.AddRange(new byte[8]);
                AddUInt32(bytes, 1);
                var record = new byte[480];
                var marker = Encoding.ASCII.GetBytes("facedata\\");
                Array.Copy(marker, 0, record, 68, marker.Length);
                bytes.AddRange(record);
                for (var table = 60; table <= 89; table++)
                    AddUInt32(bytes, 0);
            }

            return bytes.ToArray();
        }

        private static byte[] MonsterRecord(
            int id,
            int typeId,
            string name,
            string fileModel,
            int level,
            int recordSize = 1556)
        {
            var record = new byte[recordSize];
            WriteInt32(record, 0, id);
            WriteInt32(record, 4, typeId);
            WriteFixed(record, 8, name, Encoding.Unicode, 64);
            WriteFixed(record, 144, fileModel, Encoding.ASCII, 128);
            WriteInt32(record, 544, level);
            WriteInt32(record, 548, level);
            WriteInt32(record, 556, 777); // life
            WriteInt32(record, 612, 55);  // attack
            WriteInt32(record, 620, 33);  // damage_min
            WriteInt32(record, 624, 44);  // damage_max
            return record;
        }

        private static byte[] NpcRecord(int id, string name, string fileModel, int recordSize = 872)
        {
            var record = new byte[recordSize];
            WriteInt32(record, 0, id);
            WriteFixed(record, 4, name, Encoding.Unicode, 64);
            WriteInt32(record, 68, 3);
            WriteFixed(record, 80, fileModel, Encoding.ASCII, 128);
            WriteInt32(record, 212, 1001); // id_src_monster
            return record;
        }

        private static byte[] WeaponRecord(int recordSize)
        {
            var record = new byte[recordSize];
            WriteInt32(record, 0, 3001);
            WriteInt32(record, 4, 1);
            WriteInt32(record, 8, 2);
            WriteFixed(record, 12, "Тестовый клинок", Encoding.Unicode, 64);
            WriteFixed(record, 80, @"Models\weapon.ecm", Encoding.ASCII, 128);
            WriteFixed(record, 464, @"icons\sword.dds", Encoding.ASCII, 128);
            WriteInt32(record, 612, 10);   // require_level
            WriteInt32(record, 620, 5);    // level
            WriteInt32(record, 628, 11);   // damage_low
            WriteInt32(record, 636, 22);   // damage_high_max
            WriteInt32(record, 640, 3);    // magic_damage_low
            WriteInt32(record, 648, 4);    // magic_damage_high_max
            WriteInt32(record, 676, 12345); // price
            WriteInt32(record, 680, 999);  // shop_price
            WriteInt32(record, 1412, 7);   // pile_num_max
            return record;
        }

        private static byte[] MedicineRecord()
        {
            var record = new byte[376];
            WriteInt32(record, 0, 4001);
            WriteFixed(record, 12, "Зелье", Encoding.Unicode, 64);
            WriteFixed(record, 204, @"icons\potion.dds", Encoding.ASCII, 128);
            WriteInt32(record, 332, 3);    // require_level
            WriteInt32(record, 336, 1500); // cool_time
            WriteInt32(record, 340, 500);  // hp_add_total
            WriteInt32(record, 356, 77);   // price
            WriteInt32(record, 360, 55);   // shop_price
            WriteInt32(record, 364, 99);   // pile_num_max
            return record;
        }

        private static void WriteFixed(
            byte[] record,
            int offset,
            string value,
            Encoding encoding,
            int maxBytes)
        {
            var bytes = encoding.GetBytes(value ?? string.Empty);
            var count = Math.Min(bytes.Length, maxBytes);
            Buffer.BlockCopy(bytes, 0, record, offset, count);
        }

        private static void WriteInt32(byte[] target, int offset, int value)
        {
            target[offset] = (byte)(value & 0xFF);
            target[offset + 1] = (byte)((value >> 8) & 0xFF);
            target[offset + 2] = (byte)((value >> 16) & 0xFF);
            target[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void AddUInt16(List<byte> bytes, int value)
        {
            bytes.Add((byte)(value & 0xFF));
            bytes.Add((byte)((value >> 8) & 0xFF));
        }

        private static void AddUInt32(List<byte> bytes, uint value)
        {
            bytes.Add((byte)(value & 0xFF));
            bytes.Add((byte)((value >> 8) & 0xFF));
            bytes.Add((byte)((value >> 16) & 0xFF));
            bytes.Add((byte)((value >> 24) & 0xFF));
        }

        private static void AddInt32(List<byte> bytes, int value) =>
            AddUInt32(bytes, unchecked((uint)value));
    }
}
