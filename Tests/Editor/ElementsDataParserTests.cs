using System;
using System.Collections.Generic;
using System.IO;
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

            var npc = document.Npcs[0];
            Assert.AreEqual(2001, npc.Id);
            Assert.AreEqual(ElementCreatureKind.Npc, npc.Kind);
            Assert.AreEqual("Стражник", npc.Name);
            Assert.AreEqual(@"Models\NPCs\captain.ecm", npc.FileModel);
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

        private static byte[] BuildFixture(int version = 70)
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

                if (table == 38)
                {
                    AddUInt32(bytes, 2);
                    bytes.AddRange(MonsterRecord(1001, 7, "Страж", @"Models\NPCs\guard.ecm", 42));
                    bytes.AddRange(MonsterRecord(1002, 8, "Страж тьмы", @"Models\NPCs\dark.ecm", 43));
                }
                else if (table == 57)
                {
                    AddUInt32(bytes, 1);
                    bytes.AddRange(NpcRecord(2001, "Стражник", @"Models\NPCs\captain.ecm"));
                }
                else
                {
                    AddUInt32(bytes, 0);
                }
            }

            return bytes.ToArray();
        }

        private static byte[] MonsterRecord(
            int id,
            int typeId,
            string name,
            string fileModel,
            int level)
        {
            var record = new byte[1556];
            WriteInt32(record, 0, id);
            WriteInt32(record, 4, typeId);
            WriteFixed(record, 8, name, Encoding.Unicode, 64);
            WriteFixed(record, 144, fileModel, Encoding.ASCII, 128);
            WriteInt32(record, 544, level);
            WriteInt32(record, 548, level);
            return record;
        }

        private static byte[] NpcRecord(int id, string name, string fileModel)
        {
            var record = new byte[872];
            WriteInt32(record, 0, id);
            WriteFixed(record, 4, name, Encoding.Unicode, 64);
            WriteInt32(record, 68, 3);
            WriteFixed(record, 80, fileModel, Encoding.ASCII, 128);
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
