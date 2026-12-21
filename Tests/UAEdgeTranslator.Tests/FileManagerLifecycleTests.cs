namespace Opc.Ua.Edge.Translator.Tests
{
    using Opc.Ua;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using Xunit;

    /// <summary>
    /// Reflection-driven coverage of the <see cref="FileManager"/> open/read/write
    /// state machine. We use <see cref="RuntimeHelpers.GetUninitializedObject"/>
    /// to bypass the SDK-coupled constructor and seed the private fields the
    /// callbacks rely on so we can exercise every status-code branch without a
    /// running OPC UA stack.
    /// </summary>
    [Collection(WorkingDirectoryCollection.Name)]
    public class FileManagerLifecycleTests
    {
        private static readonly Type _sut = typeof(FileManager);

        private static FileManager NewBareInstance()
        {
            FileManager fm = (FileManager)RuntimeHelpers.GetUninitializedObject(_sut);

            // _handles is a Dictionary<uint, Handle>; create it so the lifecycle
            // helpers below have a backing store to add/remove entries.
            FieldInfo handlesField = _sut.GetField("_handles", BindingFlags.NonPublic | BindingFlags.Instance);
            handlesField.SetValue(fm, Activator.CreateInstance(handlesField.FieldType));

            // _nextHandle is a uint counter that the open/write callbacks bump
            // when they hand out a new id.
            FieldInfo nextHandleField = _sut.GetField("_nextHandle", BindingFlags.NonPublic | BindingFlags.Instance);
            nextHandleField.SetValue(fm, 0u);

            return fm;
        }

        [Fact]
        public void Find_throws_BadInvalidArgument_for_unknown_handle()
        {
            FileManager fm = NewBareInstance();
            MethodInfo find = _sut.GetMethod("Find", BindingFlags.NonPublic | BindingFlags.Instance);

            TargetInvocationException tie = Assert.Throws<TargetInvocationException>(
                () => find.Invoke(fm, new object[] { null, 42u }));
            ServiceResultException sre = Assert.IsType<ServiceResultException>(tie.InnerException);
            Assert.Equal((StatusCode)StatusCodes.BadInvalidArgument, sre.StatusCode);
        }

        [Fact]
        public void SetContents_updates_Size_and_is_served_to_read_handles_without_opening_one()
        {
            FileManager fm = NewBareInstance();
            Opc.Ua.FileState file = new(null);
            file.Size = Opc.Ua.PropertyState<ulong>.With<Opc.Ua.VariantBuilder>(file);
            file.OpenCount = Opc.Ua.PropertyState<ushort>.With<Opc.Ua.VariantBuilder>(file);
            _sut.GetField("_file", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(fm, file);

            const string td = "{\"name\":\"caf\u00e9\"}";
            fm.SetContents(td);

            // Setting the contents must not leave a handle behind (the old Write did).
            FieldInfo handlesField = _sut.GetField("_handles", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.Empty((System.Collections.IDictionary)handlesField.GetValue(fm));
            Assert.Equal((ulong)System.Text.Encoding.UTF8.GetByteCount(td), file.Size.Value);

            MethodInfo onOpen = _sut.GetMethod("OnOpen", BindingFlags.NonPublic | BindingFlags.Instance);
            object[] open = new object[] { null, null, null, (byte)1, 0u };
            Assert.Equal((StatusCode)StatusCodes.Good, ((ServiceResult)onOpen.Invoke(fm, open)).StatusCode);

            MethodInfo onRead = _sut.GetMethod("OnRead", BindingFlags.NonPublic | BindingFlags.Instance);
            List<byte> read = [];
            while (true)
            {
                object[] args = new object[] { null, null, null, (uint)open[4], 4, ByteString.Empty };
                Assert.Equal((StatusCode)StatusCodes.Good, ((ServiceResult)onRead.Invoke(fm, args)).StatusCode);
                ByteString chunk = (ByteString)args[5];
                if (chunk.IsNull || chunk.Length == 0)
                {
                    break;
                }

                read.AddRange(chunk.ToArray());
            }

            Assert.Equal(td, System.Text.Encoding.UTF8.GetString(read.ToArray()));
        }

        [Fact]
        public void A_read_handle_keeps_its_snapshot_when_the_contents_are_replaced()
        {
            FileManager fm = NewBareInstance();
            Opc.Ua.FileState file = new(null);
            file.Size = Opc.Ua.PropertyState<ulong>.With<Opc.Ua.VariantBuilder>(file);
            file.OpenCount = Opc.Ua.PropertyState<ushort>.With<Opc.Ua.VariantBuilder>(file);
            _sut.GetField("_file", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(fm, file);

            fm.SetContents("old");
            MethodInfo onOpen = _sut.GetMethod("OnOpen", BindingFlags.NonPublic | BindingFlags.Instance);
            object[] open = new object[] { null, null, null, (byte)1, 0u };
            onOpen.Invoke(fm, open);

            fm.SetContents("newer");

            MethodInfo onRead = _sut.GetMethod("OnRead", BindingFlags.NonPublic | BindingFlags.Instance);
            object[] args = new object[] { null, null, null, (uint)open[4], 100, ByteString.Empty };
            onRead.Invoke(fm, args);

            Assert.Equal("old", System.Text.Encoding.UTF8.GetString(((ByteString)args[5]).ToArray()));
            Assert.Equal(5ul, file.Size.Value);
        }

        [Fact]
        public void Read_handles_and_Size_follow_the_saved_file_when_it_is_rewritten_at_runtime()
        {
            FileManager fm = NewBareInstance();
            Opc.Ua.FileState file = new(null);
            file.Size = Opc.Ua.PropertyState<ulong>.With<Opc.Ua.VariantBuilder>(file);
            file.OpenCount = Opc.Ua.PropertyState<ushort>.With<Opc.Ua.VariantBuilder>(file);
            _sut.GetField("_file", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(fm, file);

            string path = Path.Combine(Path.GetTempPath(), "fm-saved-" + Guid.NewGuid().ToString("N") + ".jsonld");
            try
            {
                fm.SetContents("uploaded");
                File.WriteAllText(path, "saved");
                fm.SetContentsFile(path);
                Assert.Equal("saved", ReadAll(fm));

                // The translator rewrites the saved file, e.g. when it adds OPC UA type mappings.
                File.WriteAllText(path, "saved with mappings");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
                Assert.Equal("saved with mappings", ReadAll(fm));
                Assert.Equal((ulong)"saved with mappings".Length, file.Size.Value);

                // A file that is gone keeps the contents loaded last.
                File.Delete(path);
                Assert.Equal("saved with mappings", ReadAll(fm));
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static string ReadAll(FileManager fm)
        {
            MethodInfo onOpen = _sut.GetMethod("OnOpen", BindingFlags.NonPublic | BindingFlags.Instance);
            object[] open = new object[] { null, null, null, (byte)1, 0u };
            Assert.Equal((StatusCode)StatusCodes.Good, ((ServiceResult)onOpen.Invoke(fm, open)).StatusCode);

            MethodInfo onRead = _sut.GetMethod("OnRead", BindingFlags.NonPublic | BindingFlags.Instance);
            object[] args = new object[] { null, null, null, (uint)open[4], 1000, ByteString.Empty };
            Assert.Equal((StatusCode)StatusCodes.Good, ((ServiceResult)onRead.Invoke(fm, args)).StatusCode);

            ((System.Collections.IDictionary)_sut.GetField("_handles", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(fm)).Remove((uint)open[4]);

            ByteString chunk = (ByteString)args[5];
            return chunk.IsNull ? string.Empty : System.Text.Encoding.UTF8.GetString(chunk.ToArray());
        }

        [Fact]
        public void GetSessionId_returns_NodeId_Null_for_unknown_context()
        {
            FileManager fm = NewBareInstance();

            MethodInfo m = _sut.GetMethod("GetSessionId", BindingFlags.NonPublic | BindingFlags.Instance);
            NodeId result = (NodeId)m.Invoke(fm, new object[] { null });

            Assert.Equal(NodeId.Null, result);
        }
    }
}
