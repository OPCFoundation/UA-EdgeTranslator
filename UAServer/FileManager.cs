namespace Opc.Ua.Edge.Translator
{
    using Opc.Ua;
    using Opc.Ua.Export;
    using Opc.Ua.Server;
    using Serilog;
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;
using System.Threading;
using System.Threading.Tasks;

    public class FileManager : IDisposable
    {
        private readonly UANodeManager _nodeManager;
        private readonly FileState _file;
        private readonly Dictionary<uint, Handle> _handles = new();
        private bool _writing = false;
        private uint _nextHandle = 1;

        // WoTAssetFileType (WoT-Con §6.3.10) separates the two closes: 0:Close
        // discards an upload and WoTCon:CloseAndUpdate applies it. A plain FileType
        // (NodesetFileUpload) has only 0:Close, so there Close applies the upload.
        private readonly bool _closeDiscardsUpload;

        // NodesetFileUpload only receives nodesets, so it has no contents to read back
        // and rejects Open in Read mode instead of handing out an empty file.
        private readonly bool _writeOnly;

        // The Thing Description served to read handles (WoT-Con §6.3.10 permits Read
        // mode). Replaced, never modified, so a read handle keeps a consistent snapshot
        // while the asset is updated.
        private byte[] _contents = Array.Empty<byte>();

        // The settings file the asset's Thing Description was last saved to. The
        // translator may rewrite it at runtime (for example when OPC UA type mappings
        // are added), so read handles and Size follow the file, not the first upload.
        private string _contentsFile;
        private DateTime _contentsFileWriteTimeUtc;
        private long _contentsFileLength = -1;

        private const string _cWotCon = "http://opcfoundation.org/UA/WoT-Con/";

        private const uint _cWoTAssetManagement = 31;

        // Per-handle upload size cap. Defaults to 5 MB but can be overridden via the
        // WOT_MAX_FILE_BYTES environment variable to support very large nodesets.
        private const int _defaultMaxFileBytes = 5 * 1024 * 1024;
        private readonly int _maxFileBytes = ResolveMaxFileBytes();

        private static int ResolveMaxFileBytes()
        {
            string raw = Environment.GetEnvironmentVariable("WOT_MAX_FILE_BYTES");
            if (!string.IsNullOrEmpty(raw)
             && int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed)
             && parsed > 0)
            {
                return parsed;
            }

            return _defaultMaxFileBytes;
        }

        private class Handle
        {
            public NodeId SessionId;
            public MemoryStream Stream;
            public uint Position;
            public bool Writing;
        }

        public FileManager(UANodeManager nodeManager, FileState file, bool closeDiscardsUpload = false, bool writeOnly = false)
        {
            _nodeManager = nodeManager;
            _file = file;
            _closeDiscardsUpload = closeDiscardsUpload;
            _writeOnly = writeOnly;
            _file.Size.Value = 0;
            if (_file.LastModifiedTime != null) _file.LastModifiedTime.Value = DateTime.MinValue;
            _file.Writable.Value = false;
            _file.UserWritable.Value = false;
            _file.OpenCount.Value = 0;
            if (_file.MaxByteStringLength != null) _file.MaxByteStringLength.Value = UInt16.MaxValue;
            _file.Open.OnCall = new OpenMethodStateMethodCallHandler(OnOpen);
            _file.Read.OnCall = new ReadMethodStateMethodCallHandler(OnRead);
            _file.Write.OnCall = new WriteMethodStateMethodCallHandler(OnWrite);
            _file.GetPosition.OnCall = new GetPositionMethodStateMethodCallHandler(OnGetPosition);
            _file.SetPosition.OnCall = new SetPositionMethodStateMethodCallHandler(OnSetPosition);
            _file.Close.OnCallAsync = OnCloseAsync;
            if (!writeOnly)
            {
                _file.Size.OnSimpleReadValue = OnReadSize;
            }
        }

        /// <summary>
        /// Handler for the WoTAssetFileType <c>CloseAndUpdate</c> method: closes a
        /// handle opened for writing and applies the uploaded Thing Description.
        /// </summary>
        public async ValueTask<ServiceResult> OnCloseAndUpdateCallAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> inputArguments,
            List<Variant> outputArguments,
            CancellationToken cancellationToken)
        {
            if (inputArguments.Count < 1)
            {
                return StatusCodes.BadArgumentsMissing;
            }

            if (inputArguments[0].AsBoxedObject() is not uint fileHandle)
            {
                return StatusCodes.BadTypeMismatch;
            }

            lock (_handles)
            {
                if (!_handles.TryGetValue(fileHandle, out Handle open))
                {
                    return StatusCodes.BadInvalidArgument;
                }

                if (open.SessionId != GetSessionId(context))
                {
                    return StatusCodes.BadUserAccessDenied;
                }

                if (!open.Writing)
                {
                    return StatusCodes.BadInvalidState;
                }
            }

            ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(context, "CloseAndUpdate", mutates: true);
            if (ServiceResult.IsBad(authorized))
            {
                return authorized;
            }

            return await OnCloseAndUpdateAsync(context, method, objectId, fileHandle, cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            lock (_handles)
            {
                foreach (Handle handle in _handles.Values)
                {
                    handle.Stream.Close();
                    handle.Stream.Dispose();
                }

                _handles.Clear();
            }
        }

        private NodeId GetSessionId(ISystemContext context)
        {
            if (context is ServerSystemContext serverContext)
            {
                return serverContext.SessionId ?? NodeId.Null;
            }

            return NodeId.Null;
        }

        /// <summary>
        /// Sets the contents served to handles opened in Read mode - for an asset, the
        /// Thing Description it was onboarded with - and updates Size and LastModifiedTime.
        /// </summary>
        public void SetContents(string contents)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(contents ?? string.Empty);

            lock (_handles)
            {
                UpdateContents(bytes, DateTime.UtcNow);
            }
        }

        /// <summary>
        /// Records the settings file the asset's Thing Description was saved to and loads
        /// it. From then on, read handles and Size serve the version last saved to that
        /// file, including changes the translator makes to it at runtime.
        /// </summary>
        public void SetContentsFile(string path)
        {
            lock (_handles)
            {
                _contentsFile = path;
                _contentsFileLength = -1;
                RefreshFromContentsFile();
            }
        }

        // Callers hold the _handles lock.
        private void UpdateContents(byte[] bytes, DateTime lastModifiedUtc)
        {
            _contents = bytes;

            ISystemContext context = _nodeManager?.SystemContext;
            _file.Size.Value = (ulong)bytes.Length;
            _file.Size.ClearChangeMasks(context, false);

            if (_file.LastModifiedTime != null)
            {
                _file.LastModifiedTime.Value = lastModifiedUtc;
                _file.LastModifiedTime.ClearChangeMasks(context, false);
            }
        }

        // Reloads the saved settings file when it changed since it was last loaded.
        // When it is missing or unreadable, the contents loaded last are kept.
        // Callers hold the _handles lock.
        private void RefreshFromContentsFile()
        {
            if (string.IsNullOrEmpty(_contentsFile))
            {
                return;
            }

            try
            {
                FileInfo info = new(_contentsFile);
                if (!info.Exists
                    || (info.Length == _contentsFileLength && info.LastWriteTimeUtc == _contentsFileWriteTimeUtc))
                {
                    return;
                }

                byte[] bytes = File.ReadAllBytes(_contentsFile);
                _contentsFileLength = bytes.Length;
                _contentsFileWriteTimeUtc = info.LastWriteTimeUtc;
                UpdateContents(bytes, info.LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Logger.Warning(ex, "Could not read the saved WoT file {FileName}; serving the contents loaded last.", _contentsFile);
            }
        }

        private ServiceResult OnReadSize(ISystemContext context, NodeState node, ref Variant value)
        {
            lock (_handles)
            {
                RefreshFromContentsFile();
                value = Variant.From((ulong)(_contents ?? Array.Empty<byte>()).Length);
            }

            return ServiceResult.Good;
        }

        // Callers hold the _handles lock. Clearing the change masks is what
        // notifies monitored items; setting the value alone does not.
        private void UpdateOpenCount()
        {
            _file.OpenCount.Value = (ushort)_handles.Count;
            _file.OpenCount.ClearChangeMasks(_nodeManager?.SystemContext, false);
        }

        private Handle Find(ISystemContext _context, uint fileHandle)
        {
            Handle handle;

            lock (_handles)
            {
                if (!_handles.TryGetValue(fileHandle, out handle))
                {
                    throw new ServiceResultException(StatusCodes.BadInvalidArgument);
                }

                if (handle.SessionId != GetSessionId(_context))
                {
                    throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
                }
            }

            return handle;
        }

        private ServiceResult OnOpen(
        ISystemContext _context,
        MethodState _method,
        NodeId _objectId,
        byte mode,
        ref uint fileHandle)
        {
            if (mode != 1 && mode != 6)
            {
                return StatusCodes.BadNotSupported;
            }

            if (mode == 1 && _writeOnly)
            {
                return new ServiceResult(StatusCodes.BadNotSupported, new Opc.Ua.LocalizedText("This file can only be opened for writing (mode 6)."));
            }

            // A writable handle takes the single write lock, so it must be authorized
            // before it is granted: authorizing only at Write/Close would let any client
            // hold the lock and keep legitimate management clients from writing.
            if (mode == 6)
            {
                ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(_context, "WoTFile.Open", mutates: true);
                if (ServiceResult.IsBad(authorized))
                {
                    return authorized;
                }
            }

            lock (_handles)
            {
                if (_handles.Count >= 10)
                {
                    return StatusCodes.BadTooManyOperations;
                }

                if (_writing && mode != 1)
                {
                    return StatusCodes.BadInvalidState;
                }

                if (mode == 1)
                {
                    RefreshFromContentsFile();
                }

                Handle handle = new()
                {
                    SessionId = GetSessionId(_context),
                    Stream = mode == 1 ? new MemoryStream(_contents ?? Array.Empty<byte>(), writable: false) : new MemoryStream(),
                    Position = 0
                };

                if (mode == 6)
                {
                    _writing = handle.Writing = true;
                }

                lock (_handles)
                {
                    fileHandle = ++_nextHandle;
                    _handles.Add(fileHandle, handle);
                    UpdateOpenCount();
                }
            }

            return ServiceResult.Good;
        }

        private ServiceResult OnGetPosition(
        ISystemContext _context,
        MethodState _method,
        NodeId _objectId,
        uint fileHandle,
        ref ulong position)
        {
            Handle handle = Find(_context, fileHandle);
            position = (ulong)handle.Stream.Position;
            return StatusCodes.Good;
        }

        private ServiceResult OnSetPosition(
            ISystemContext _context,
            MethodState _method,
            NodeId _objectId,
            uint fileHandle,
            ulong position)
        {
            Handle handle = Find(_context, fileHandle);
            handle.Stream.Seek((long)position, SeekOrigin.Begin);
            return StatusCodes.Good;
        }

        private ServiceResult OnRead(
        ISystemContext _context,
        MethodState _method,
        NodeId _objectId,
        uint fileHandle,
        int length,
        ref ByteString data)
        {
            lock (_handles)
            {
                Handle handle = Find(_context, fileHandle);

                if (handle.Writing)
                {
                    return StatusCodes.BadInvalidState;
                }

                if (length > 0)
                {
                    byte[] buffer = new byte[length];
                    int bytesRead = handle.Stream.Read(buffer, 0, length);

                    // Return only the bytes actually read
                    if (bytesRead < length)
                    {
                        Array.Resize(ref buffer, bytesRead);
                    }
                    data = (ByteString)buffer;
                }
                else
                {
                    data = (ByteString)Array.Empty<byte>();
                }
            }

            return StatusCodes.Good;
        }

        private ServiceResult OnWrite(
            ISystemContext _context,
            MethodState _method,
            NodeId _objectId,
            uint fileHandle,
            ByteString data)
        {
            ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(_context, "WoTFile.Write", mutates: true);
            if (ServiceResult.IsBad(authorized))
            {
                return authorized;
            }

            lock (_handles)
            {
                Handle handle = Find(_context, fileHandle);

                if (!handle.Writing)
                {
                    return StatusCodes.BadInvalidState;
                }

                if (!data.IsNull && data.Length > 0)
                {
                    // enforce a per-handle upload cap to prevent unbounded
                    // memory growth via repeated chunked Write() calls.
                    long projected = handle.Stream.Length + data.Length;
                    if (projected > _maxFileBytes)
                    {
                        Log.Logger.Warning("Rejecting WoT file upload: size {Projected} exceeds configured cap {Cap} bytes.", projected, _maxFileBytes);
                        return new ServiceResult(StatusCodes.BadOutOfMemory, new Opc.Ua.LocalizedText($"Upload exceeds maximum allowed size of {_maxFileBytes} bytes."));
                    }

                    handle.Stream.Write(data.Span);
                }
            }

            return StatusCodes.Good;
        }

        private async ValueTask<CloseMethodStateResult> OnCloseAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            uint fileHandle,
            CancellationToken cancellationToken)
        {
            // A read handle has nothing to apply, and on a WoTAssetFileType Close discards
            // an upload (CloseAndUpdate applies it), so both are simply released - without
            // authorization, so any client can always release its own handle.
            lock (_handles)
            {
                if (!_handles.TryGetValue(fileHandle, out Handle open))
                {
                    return new CloseMethodStateResult { ServiceResult = StatusCodes.BadInvalidArgument };
                }

                if (open.SessionId != GetSessionId(context))
                {
                    return new CloseMethodStateResult { ServiceResult = StatusCodes.BadUserAccessDenied };
                }

                if (!open.Writing || _closeDiscardsUpload)
                {
                    if (open.Writing)
                    {
                        _writing = false;
                    }

                    _handles.Remove(fileHandle);
                    UpdateOpenCount();
                    open.Stream.Dispose();
                    return new CloseMethodStateResult { ServiceResult = ServiceResult.Good };
                }
            }

            ServiceResult authorized = WotCon.AssetManagementAuthorization.Authorize(context, "Close", mutates: true);
            if (ServiceResult.IsBad(authorized))
            {
                return new CloseMethodStateResult { ServiceResult = authorized };
            }

            return new CloseMethodStateResult
            {
                ServiceResult = await OnCloseAndUpdateAsync(context, method, objectId, fileHandle, cancellationToken).ConfigureAwait(false)
            };
        }

        private async ValueTask<ServiceResult> OnCloseAndUpdateAsync(
            ISystemContext _context,
            MethodState _method,
            NodeId _objectId,
            uint fileHandle,
            CancellationToken cancellationToken)
        {
            Handle handle;

            lock (_handles)
            {
                if (!_handles.TryGetValue(fileHandle, out handle))
                {
                    return StatusCodes.BadInvalidArgument;
                }

                if (handle.SessionId != GetSessionId(_context))
                {
                    return StatusCodes.BadUserAccessDenied;
                }

                // Only the writer releases the write lock; closing a read handle must not.
                if (handle.Writing)
                {
                    _writing = false;
                }

                _handles.Remove(fileHandle);
                UpdateOpenCount();
            }

            try
            {
                handle.Stream.Close();

                string contents = Encoding.UTF8.GetString(handle.Stream.ToArray());

                ushort WoTConNamespaceIndex = (ushort)_nodeManager.Server.NamespaceUris.GetIndex(_cWotCon);

                if (_file.Parent.NodeId == new NodeId(_cWoTAssetManagement, WoTConNamespaceIndex))
                {
                    string filename = Path.GetRandomFileName();

                    using (Stream stream = new MemoryStream(Encoding.UTF8.GetBytes(contents)))
                    {
                        UANodeSet nodeSet = UANodeSet.Read(stream);
                        if ((nodeSet.Models != null) && (nodeSet.Models.Length > 0))
                        {
                            filename = nodeSet.Models[0].ModelUri.Replace("http://", "").Replace(".", "_").Replace("/", "_").TrimEnd('_');
                        }
                    }

                    string nodesetsDir = Path.Combine(Directory.GetCurrentDirectory(), "nodesets");
                    string targetPath = Path.Combine(nodesetsDir, SanitizeFileName(filename) + ".nodeset2.xml");
                    AtomicWriteAllText(targetPath, contents);
                }
                else
                {
                    bool writeContent = true;
                    if (string.IsNullOrEmpty(contents))
                    {
                        // the user closed the file transfer without content: Try to load contents locally instead
                        writeContent = false;
                        string fallbackPath = Path.Combine(
                            Directory.GetCurrentDirectory(),
                            "settings",
                            SanitizeFileName(_file.Parent.DisplayName.Text) + ".jsonld");
                        contents = File.ReadAllText(fallbackPath);
                    }

                    await _nodeManager.OnboardAssetFromWoTFileAsync(_file.Parent, contents).ConfigureAwait(false);

                    _nodeManager.RaiseModelChangedEvent(_file.Parent.NodeId, ModelChangeStructureVerbMask.NodeAdded);

                    string settingsPath = Path.Combine(
                        Directory.GetCurrentDirectory(),
                        "settings",
                        SanitizeFileName(_file.Parent.DisplayName.Text) + ".jsonld");

                    if (writeContent)
                    {
                        AtomicWriteAllText(settingsPath, contents);
                    }

                    SetContentsFile(settingsPath);
                }

                return ServiceResult.Good;
            }
            catch (Exception ex)
            {
                // Log full exception server-side, return only a generic status to
                // the OPC UA client to avoid leaking internal exception text or
                // stack traces over the wire.
                Log.Logger.Error(ex, "Failed to process file close and update for file: {FileName}", _file.Parent.DisplayName.Text);
                return new ServiceResult(StatusCodes.BadDecodingError);
            }
            finally
            {
                handle.Stream.Dispose();
            }
        }

        // Reject any character that is not legal in a file name on the host OS,
        // and explicitly strip path separators / parent-directory tokens so a
        // crafted ModelUri or DisplayName cannot escape the intended folder.
        private string SanitizeFileName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return "unnamed";
            }

            string trimmed = raw.Replace("..", "_");
            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder sb = new StringBuilder(trimmed.Length);
            foreach (char c in trimmed)
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }

            string result = sb.ToString().Trim('.', ' ');
            return string.IsNullOrEmpty(result) ? "unnamed" : result;
        }

        // Write to a temp file in the same directory, flush to disk, then
        // atomically replace the destination so a crash mid-write can never
        // leave the on-disk nodeset/asset in a half-written / corrupt state.
        private void AtomicWriteAllText(string targetPath, string contents)
        {
            string directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");

            try
            {
                using (FileStream fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (StreamWriter writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
                {
                    writer.Write(contents);
                    writer.Flush();
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(targetPath))
                {
                    File.Replace(tempPath, targetPath, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(tempPath, targetPath);
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // best-effort cleanup
                }

                throw;
            }
        }
    }
}
