using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace WinBar
{
    /// <summary>
    /// Run on an STA. Explorer can rename collisions, skip a file or cancel part way through a batch.
    /// Use the Shell's actual destination items instead of inferring success from a directory watcher.
    /// </summary>
    internal static class ShellPaste
    {
        private const uint RenameOnCollision = 0x8, AllowUndo = 0x40;
        private const uint NoConnectedElements = 0x2000, WantNukeWarning = 0x4000,
            RecycleOnDelete = 0x00080000, AddUndoRecord = 0x20000000;

        private static IFileOperation CreateOperation()
        {
            var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!;
            return (IFileOperation)Activator.CreateInstance(type)!;
        }

        internal static string[] Execute(string folder, IEnumerable<string> files, bool move)
        {
            var sink = new Progress(Path.TrimEndingDirectorySeparator(folder));
            try
            {
                var op = CreateOperation();
                try
                {
                    op.SetOperationFlags(RenameOnCollision | AllowUndo);
                    var target = FromPath(folder);
                    try
                    {
                        foreach (var path in files)
                        {
                            IShellItem source;
                            try { source = FromPath(path); }
                            catch (IOException ex)
                            {
                                // A partially completed cut can contain files already moved by the first attempt.
                                Config.Log("Paste source: " + ex.Message);
                                continue;
                            }
                            try
                            {
                                if (move) op.MoveItem(source, target, null, sink);
                                else op.CopyItem(source, target, null, sink);
                            }
                            finally { Marshal.ReleaseComObject(source); }
                        }
                        op.PerformOperations();
                    }
                    finally { Marshal.ReleaseComObject(target); }
                }
                finally { Marshal.ReleaseComObject(op); }
            }
            catch (Exception ex) { Config.Log("Paste: " + ex.Message); }
            return sink.Completed.ToArray();
        }

        /// <summary>One Shell operation with a separate receipt for each original path, even on partial cancellation.</summary>
        internal static string[] Recycle(IEnumerable<string> files)
        {
            var pending = new Dictionary<string, Progress>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var op = CreateOperation();
                try
                {
                    op.SetOperationFlags(RecycleOnDelete | AddUndoRecord | WantNukeWarning | NoConnectedElements);
                    foreach (var path in files)
                    {
                        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) is "" or "." or ".." ||
                            pending.ContainsKey(path) || !Path.Exists(path)) continue;
                        IShellItem source;
                        try { source = FromPath(path); }
                        catch (IOException ex)
                        {
                            Config.Log("Recycle source: " + ex.Message);
                            continue;
                        }
                        var sink = new Progress(destination: null);
                        try { op.DeleteItem(source, sink); }
                        finally { Marshal.ReleaseComObject(source); }
                        pending.Add(path, sink);
                    }
                    if (pending.Count != 0) op.PerformOperations();
                }
                finally { Marshal.ReleaseComObject(op); }
            }
            catch (Exception ex) { Config.Log("Recycle: " + ex.Message); }
            return pending.Where(pair => pair.Value.Recycled).Select(pair => pair.Key).ToArray();
        }

        private static IShellItem FromPath(string path)
        {
            var iid = typeof(IShellItem).GUID;
            Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var item));
            return item;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem item);

        // Unused entries only preserve vtable positions (ShObjIdl_core.h).
        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler();
            void GetParent();
            void GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string path);
        }

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation
        {
            void Advise();
            void Unadvise();
            void SetOperationFlags(uint flags);
            void SetProgressMessage();
            void SetProgressDialog();
            void SetProperties();
            void SetOwnerWindow();
            void ApplyPropertiesToItem();
            void ApplyPropertiesToItems();
            void RenameItem();
            void RenameItems();
            void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IProgressSink progress);
            void MoveItems();
            void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? name, IProgressSink progress);
            void CopyItems();
            void DeleteItem(IShellItem item, IProgressSink progress);
            void DeleteItems();
            void NewItem();
            void PerformOperations();
        }

        [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IProgressSink
        {
            void StartOperations();
            void FinishOperations(int result);
            void PreRenameItem(uint flags, IntPtr item, IntPtr name);
            void PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
            void PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
            void PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IShellItem? created);
            void PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name);
            void PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IShellItem? created);
            [PreserveSig] int PreDeleteItem(uint flags, IntPtr item);
            void PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created);
            void PreNewItem(uint flags, IntPtr folder, IntPtr name);
            void PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created);
            void UpdateProgress(uint total, uint done);
            void ResetTimer();
            void PauseTimer();
            void ResumeTimer();
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class Progress(string? destination) : IProgressSink
        {
            internal readonly List<string> Completed = new();
            internal bool Recycled { get; private set; }
            private void Add(int result, IShellItem? created)
            {
                if (destination == null || result < 0 || created == null) return;
                try
                {
                    created.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out var path);
                    if (string.Equals(Path.GetDirectoryName(path), destination, StringComparison.OrdinalIgnoreCase))
                        Completed.Add(path);
                }
                catch (Exception ex) { Config.Log("Paste destination: " + ex.Message); }
            }

            public void PostMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IShellItem? created) => Add(result, created);
            public void PostCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name, int result, IShellItem? created) => Add(result, created);
            public void StartOperations() { }
            public void FinishOperations(int result) { }
            public void PreRenameItem(uint flags, IntPtr item, IntPtr name) { }
            public void PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) { }
            public void PreMoveItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) { }
            public void PreCopyItem(uint flags, IntPtr item, IntPtr folder, IntPtr name) { }
            public int PreDeleteItem(uint flags, IntPtr item)
            {
                // Abort if the Shell is about to bypass the bin. Leave any callbacks from a paste alone.
                const uint RecycleIfPossible = 0x80; // TSF_DELETE_RECYCLE_IF_POSSIBLE
                const int Abort = unchecked((int)0x80004004); // E_ABORT
                return destination == null && (flags & RecycleIfPossible) == 0 ? Abort : 0;
            }
            public void PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created)
            {
                // Only a successful recycle returns the new item in the bin.
                Recycled = result >= 0 && created != IntPtr.Zero;
            }
            public void PreNewItem(uint flags, IntPtr folder, IntPtr name) { }
            public void PostNewItem(uint flags, IntPtr folder, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created) { }
            public void UpdateProgress(uint total, uint done) { }
            public void ResetTimer() { }
            public void PauseTimer() { }
            public void ResumeTimer() { }
        }
    }
}
