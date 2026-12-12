using System;
using System.Runtime.InteropServices;

namespace LumiShare.ShellExt
{
    /// <summary>
    /// Minimal COM declarations for the shell interfaces used by the verb.
    /// IIDs and vtable order verified against the Windows 11 SDK headers
    /// (shobjidl_core.h / ocidl.h in Windows Kits 10.0.26100.0).
    /// Only the slots actually called are given real signatures; earlier
    /// slots are placeholders that keep the vtable layout intact.
    /// </summary>
    public static class ShellCom
    {
        public const int S_OK = 0;
        public const int E_FAIL = unchecked((int)0x80004005);
        public const int E_NOTIMPL = unchecked((int)0x80004001);
        public const int E_NOINTERFACE = unchecked((int)0x80004002);

        /// <summary>ECS_ENABLED. See EXPCMDSTATE in shobjidl_core.h.</summary>
        public const uint ECS_ENABLED = 0x0;
        /// <summary>ECS_HIDDEN. See EXPCMDSTATE in shobjidl_core.h.</summary>
        public const uint ECS_HIDDEN = 0x2;

        /// <summary>SIGDN_FILESYSPATH. See SIGDN in shobjidl_core.h.</summary>
        public const uint SIGDN_FILESYSPATH = 0x80058000;

        public static readonly Guid IID_IExplorerCommand = new Guid("A08CE4D0-FA25-44AB-B57C-C7B1C323E0B9");
        public static readonly Guid IID_IShellItemArray = new Guid("B63EA76D-1F85-456F-A19C-48159EFA858B");
        public static readonly Guid IID_IShellItem = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
        public static readonly Guid IID_IObjectWithSite = new Guid("FC4801A3-2BA9-11CF-A229-00AA003D7352");
    }

    [ComImport]
    [ComVisible(false)]
    [Guid("A08CE4D0-FA25-44AB-B57C-C7B1C323E0B9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IExplorerCommand
    {
        int GetTitle(IShellItemArray psiItemArray,
                     [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);

        int GetIcon(IShellItemArray psiItemArray,
                    [MarshalAs(UnmanagedType.LPWStr)] out string ppszIcon);

        int GetToolTip(IShellItemArray psiItemArray,
                       [MarshalAs(UnmanagedType.LPWStr)] out string ppszInfotip);

        int GetCanonicalName(out Guid pguidCommandName);

        // MarshalAs(Bool) = 4-byte Win32 BOOL. The C# bool default in COM
        // interop is 2-byte VARIANT_BOOL, which corrupts the native caller's
        // stack layout (see implementation note on GetState).
        int GetState(IShellItemArray psiItemArray, [MarshalAs(UnmanagedType.Bool)] bool fOkToBeSlow, out uint pCmdState);

        int Invoke(IShellItemArray psiItemArray, IntPtr pbc);

        int GetFlags(out uint pFlags);

        int EnumSubCommands(out IntPtr ppEnum);
    }

    [ComImport]
    [ComVisible(false)]
    [Guid("FC4801A3-2BA9-11CF-A229-00AA003D7352")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IObjectWithSite
    {
        int SetSite([MarshalAs(UnmanagedType.IUnknown)] object punkSite);

        int GetSite(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object site);
    }

    [ComImport]
    [ComVisible(false)]
    [Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItemArray
    {
        // BindToHandler, GetPropertyStore, GetPropertyDescriptionList, GetAttributes:
        // placeholder slots (never called) so GetCount/GetItemAt land on the
        // correct vtable offsets.
        int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
        int GetPropertyStore(uint flags, ref Guid riid, out IntPtr ppv);
        int GetPropertyDescriptionList(ref Guid keyType, ref Guid riid, out IntPtr ppv);
        int GetAttributes(uint attribFlags, uint sfgaoMask, out uint psfgaoAttribs);

        int GetCount(out uint pdwNumItems);
        int GetItemAt(uint dwIndex, out IShellItem ppsi);
    }

    [ComImport]
    [ComVisible(false)]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IShellItem
    {
        // BindToHandler, GetParent: placeholder slots (never called).
        int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        int GetParent(out IShellItem ppsi);

        int GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
    }
}
