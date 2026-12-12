using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace LumiShare.ShellExt
{
    /// <summary>
    /// Windows 11 context-menu verb "发送到华为分享".
    ///
    /// The compact (new) Windows 11 menu only surfaces IExplorerCommand
    /// verbs; plain registry "command" verbs like the ones in the installer
    /// before this extension only appear under "显示更多选项". This class is
    /// activated by Explorer through the ExplorerCommandHandler registry
    /// value pointing at the coclass GUID below, and Invoke() simply shells
    /// out to HuaweiShare.exe --send with every selected path, exactly like
    /// the legacy verb did.
    ///
    /// Every method is wrapped in try/catch and reports failures as HRESULTs:
    /// exceptions must never escape into Explorer, whose stability depends
    /// on in-proc servers behaving.
    /// </summary>
    [ComVisible(true)]
    [Guid("90C57128-9555-476A-8421-EFE164D0CBDF")]
    [ProgId("LumiShare.HuaweiShareExplorerCommand")]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class HuaweiShareExplorerCommand : IExplorerCommand, IObjectWithSite
    {
        private const string Title = "发送到华为分享";
        private const string AppExeName = "HuaweiShare.exe";

        private static readonly Guid CanonicalName = new Guid("967146F7-2FF7-4204-9935-F4A67B8478F6");

        private object _site;

        public int GetTitle(IShellItemArray psiItemArray, out string ppszName)
        {
            try
            {
                ppszName = Title;
                return ShellCom.S_OK;
            }
            catch
            {
                ppszName = null;
                return ShellCom.E_FAIL;
            }
        }

        public int GetIcon(IShellItemArray psiItemArray, out string ppszIcon)
        {
            try
            {
                var exe = ResolveAppExePath();
                // Resource string "<path>,<index>": first icon group of the exe.
                ppszIcon = string.IsNullOrEmpty(exe) ? null : exe + ",0";
                return ShellCom.S_OK;
            }
            catch
            {
                ppszIcon = null;
                return ShellCom.E_FAIL;
            }
        }

        public int GetToolTip(IShellItemArray psiItemArray, out string ppszInfotip)
        {
            try
            {
                ppszInfotip = Title;
                return ShellCom.S_OK;
            }
            catch
            {
                ppszInfotip = null;
                return ShellCom.E_FAIL;
            }
        }

        public int GetCanonicalName(out Guid pguidCommandName)
        {
            try
            {
                pguidCommandName = CanonicalName;
                return ShellCom.S_OK;
            }
            catch
            {
                pguidCommandName = Guid.Empty;
                return ShellCom.E_FAIL;
            }
        }

        // fOkToBeSlow is a Win32 BOOL (4 bytes). Without the explicit marshaling
        // below, C# bool defaults to 2-byte VARIANT_BOOL in COM interop, which
        // misaligns the native caller's stack and crashes Explorer with an
        // AccessViolation when it probes the verb (e.g. on folder navigation).
        // Managed-to-managed test calls did not expose this because both sides
        // shared the same wrong convention.
        public int GetState(IShellItemArray psiItemArray, [MarshalAs(UnmanagedType.Bool)] bool fOkToBeSlow, out uint pCmdState)
        {
            try
            {
                // Hide only when we can positively see an empty selection.
                // A null array also occurs for background (folder) menus, where
                // the verb must stay visible, so it counts as enabled.
                uint count;
                pCmdState = TryGetCount(psiItemArray, out count) && count == 0
                    ? ShellCom.ECS_HIDDEN
                    : ShellCom.ECS_ENABLED;
                return ShellCom.S_OK;
            }
            catch
            {
                pCmdState = ShellCom.ECS_ENABLED;
                return ShellCom.S_OK;
            }
        }

        public int Invoke(IShellItemArray psiItemArray, IntPtr pbc)
        {
            try
            {
                var paths = ResolvePaths(psiItemArray);
                if (paths.Count == 0)
                    return ShellCom.E_FAIL;

                var exe = ResolveAppExePath();
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                    return ShellCom.E_FAIL;

                var startInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = SendCommandLine.BuildArguments(paths),
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(exe),
                };
                Process.Start(startInfo);
                return ShellCom.S_OK;
            }
            catch
            {
                return ShellCom.E_FAIL;
            }
        }

        public int GetFlags(out uint pFlags)
        {
            try
            {
                // ECF_DEFAULT (0): plain menu item.
                pFlags = 0;
                return ShellCom.S_OK;
            }
            catch
            {
                pFlags = 0;
                return ShellCom.E_FAIL;
            }
        }

        public int EnumSubCommands(out IntPtr ppEnum)
        {
            // No subcommands; the verb is a single flat item.
            ppEnum = IntPtr.Zero;
            return ShellCom.E_NOTIMPL;
        }

        public int SetSite(object punkSite)
        {
            try
            {
                _site = punkSite;
                return ShellCom.S_OK;
            }
            catch
            {
                return ShellCom.E_FAIL;
            }
        }

        public int GetSite(ref Guid riid, out object site)
        {
            try
            {
                site = _site;
                return _site != null ? ShellCom.S_OK : ShellCom.E_NOINTERFACE;
            }
            catch
            {
                site = null;
                return ShellCom.E_FAIL;
            }
        }

        /// <summary>
        /// HuaweiShare.exe sits next to this DLL in the install folder.
        /// Assembly.Location is the DLL path even though the host process
        /// here is Explorer.exe, so it is the reliable anchor.
        /// </summary>
        private static string ResolveAppExePath()
        {
            var dllPath = typeof(HuaweiShareExplorerCommand).Assembly.Location;
            var dir = string.IsNullOrEmpty(dllPath) ? null : Path.GetDirectoryName(dllPath);
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, AppExeName);
        }

        private bool TryGetCount(IShellItemArray array, out uint count)
        {
            count = 0;
            try
            {
                if (array != null && array.GetCount(out count) == ShellCom.S_OK)
                    return true;

                var siteArray = QuerySiteArray();
                if (siteArray != null && siteArray.GetCount(out count) == ShellCom.S_OK)
                    return true;
            }
            catch
            {
                // fall through: unknown selection state
            }

            return false;
        }

        private List<string> ResolvePaths(IShellItemArray psiItemArray)
        {
            var paths = new List<string>();

            var array = psiItemArray ?? QuerySiteArray();
            if (array != null)
            {
                uint count;
                if (array.GetCount(out count) == ShellCom.S_OK)
                {
                    for (uint i = 0; i < count; i++)
                    {
                        IShellItem item;
                        if (array.GetItemAt(i, out item) != ShellCom.S_OK || item == null)
                            continue;

                        string path;
                        if (item.GetDisplayName(ShellCom.SIGDN_FILESYSPATH, out path) == ShellCom.S_OK
                            && !string.IsNullOrEmpty(path))
                        {
                            paths.Add(path);
                        }
                    }
                }
            }

            if (paths.Count == 0)
            {
                // Last resort: the site itself may expose a single IShellItem
                // (happens for some background/folder invocations).
                var single = _site as IShellItem;
                if (single != null)
                {
                    string path;
                    if (single.GetDisplayName(ShellCom.SIGDN_FILESYSPATH, out path) == ShellCom.S_OK
                        && !string.IsNullOrEmpty(path))
                    {
                        paths.Add(path);
                    }
                }
            }

            return paths;
        }

        private IShellItemArray QuerySiteArray()
        {
            try
            {
                return _site as IShellItemArray;
            }
            catch
            {
                return null;
            }
        }
    }
}
