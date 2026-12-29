using System;
using System.Runtime.InteropServices;

namespace SimpleFileExplorer.Framework.Shell;

internal static class ShellContextMenuNative {
	public static readonly Guid IidIShellFolder = new("000214E6-0000-0000-C000-000000000046");
	public static readonly Guid IidIDataObject = new("0000010E-0000-0000-C000-000000000046");
	public static readonly Guid IidIContextMenu = new("000214e4-0000-0000-c000-000000000046");
	public static readonly Guid IidIContextMenu2 = new("000214f4-0000-0000-c000-000000000046");
	public static readonly Guid IidIContextMenu3 = new("BCFCE0A0-EC17-11d0-8D10-00A0C90F2719");

	public const uint ShopFilePath = 0x00000002;

	// OPEN_AS_INFO_FLAGS
	public const int OaifAllowRegistration = 0x00000001;
	public const int OaifRegisterExt = 0x00000002;
	public const int OaifExec = 0x00000004;

	// QueryContextMenu uFlags
	public const uint CmfNormal = 0x00000000;
	public const uint CmfExplore = 0x00000004;
	public const uint CmfExtendedVerbs = 0x00000100;

	// TrackPopupMenuEx flags
	public const uint TpmRightButton = 0x0002;
	public const uint TpmReturnCmd = 0x0100;

	// CMINVOKECOMMANDINFOEX flags
	public const uint CmicMaskUnicode = 0x00004000;
	public const uint CmicMaskShiftDown = 0x10000000;
	public const uint CmicMaskPtInvoke = 0x20000000;
	public const uint CmicMaskControlDown = 0x40000000;
	public const int SwShowNormal = 1;

	// Owner-draw / submenu Win32 messages forwarded to IContextMenu2 / IContextMenu3
	public const int WmDrawItem = 0x002B;
	public const int WmMeasureItem = 0x002C;
	public const int WmInitMenuPopup = 0x0117;
	public const int WmMenuChar = 0x0120;

	[StructLayout(LayoutKind.Sequential)]
	public struct Win32Point {
		public int X;
		public int Y;

		public Win32Point(int x, int y) {
			X = x;
			Y = y;
		}
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	public struct OpenAsInfo {
		[MarshalAs(UnmanagedType.LPWStr)]
		public string pcszFile;

		[MarshalAs(UnmanagedType.LPWStr)]
		public string? pcszClass;

		public int oaifInFlags;
	}

	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	public struct CmInvokeCommandInfoEx {
		public uint cbSize;
		public uint fMask;
		public nint hwnd;
		public nint lpVerb;

		[MarshalAs(UnmanagedType.LPStr)]
		public string? lpParameters;

		[MarshalAs(UnmanagedType.LPStr)]
		public string? lpDirectory;

		public int nShow;
		public uint dwHotKey;
		public nint hIcon;

		[MarshalAs(UnmanagedType.LPStr)]
		public string? lpTitle;

		public nint lpVerbW;

		[MarshalAs(UnmanagedType.LPWStr)]
		public string? lpParametersW;

		[MarshalAs(UnmanagedType.LPWStr)]
		public string? lpDirectoryW;

		[MarshalAs(UnmanagedType.LPWStr)]
		public string? lpTitleW;

		public Win32Point ptInvoke;
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool SHObjectProperties(
		nint hwnd,
		uint shopObjectType,
		string pszObjectName,
		string? pszPropertyPage
	);

	[DllImport("shell32.dll", ExactSpelling = true)]
	public static extern int SHCreateDataObject(
		nint pidlFolder,
		uint cidl,
		[MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] apidl,
		nint pdtInner,
		in Guid riid,
		out nint ppv
	);

	[DllImport("shell32.dll", ExactSpelling = true)]
	public static extern int SHMultiFileProperties(
		nint pdtobj,
		uint dwFlags
	);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	public static extern int SHOpenWithDialog(nint hwndParent, in OpenAsInfo poainfo);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	public static extern int SHParseDisplayName(
		string pszName,
		nint pbc,
		out nint ppidl,
		uint sfgaoIn,
		out uint psfgaoOut
	);

	[DllImport("shell32.dll", ExactSpelling = true)]
	public static extern int SHBindToParent(
		nint pidl,
		in Guid riid,
		[MarshalAs(UnmanagedType.Interface)] out IShellFolder? ppv,
		out nint ppidlLast
	);

	[DllImport("shell32.dll", ExactSpelling = true)]
	public static extern int SHGetDesktopFolder([MarshalAs(UnmanagedType.Interface)] out IShellFolder? ppshf);

	[DllImport("shell32.dll", ExactSpelling = true)]
	public static extern nint ILFindLastID(nint pidl);

	[DllImport("shell32.dll", ExactSpelling = true)]
	public static extern int SHOpenFolderAndSelectItems(
		nint pidlFolder,
		uint cidl,
		[MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[]? apidl,
		uint dwFlags
	);

	[DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
	public static extern nint CreatePopupMenu();

	[DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	public static extern bool DestroyMenu(nint hMenu);

	[DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
	public static extern int GetMenuItemCount(nint hMenu);

	[DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
	public static extern uint TrackPopupMenuEx(
		nint hmenu,
		uint fuFlags,
		int x,
		int y,
		nint hwnd,
		nint lptpm
	);

	[ComImport]
	[Guid("000214E6-0000-0000-C000-000000000046")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IShellFolder {
		[PreserveSig]
		int ParseDisplayName(
			nint hwnd,
			nint pbc,
			[MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName,
			out uint pchEaten,
			out nint ppidl,
			ref uint pdwAttributes
		);

		[PreserveSig]
		int EnumObjects(nint hwnd, uint grfFlags, out nint ppenumIDList);

		[PreserveSig]
		int BindToObject(
			nint pidl,
			nint pbc,
			in Guid riid,
			[MarshalAs(UnmanagedType.Interface)] out IShellFolder? ppv
		);

		[PreserveSig]
		int BindToStorage(nint pidl, nint pbc, in Guid riid, out nint ppv);

		[PreserveSig]
		int CompareIDs(nint lParam, nint pidl1, nint pidl2);

		[PreserveSig]
		int CreateViewObject(
			nint hwndOwner,
			in Guid riid,
			[MarshalAs(UnmanagedType.Interface)] out IContextMenu? ppv
		);

		[PreserveSig]
		int GetAttributesOf(
			uint cidl,
			[MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] nint[] apidl,
			ref uint rgfInOut
		);

		[PreserveSig]
		int GetUIObjectOf(
			nint hwndOwner,
			uint cidl,
			[MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] nint[] apidl,
			in Guid riid,
			nint rgfReserved,
			[MarshalAs(UnmanagedType.Interface)] out IContextMenu? ppv
		);

		[PreserveSig]
		int GetDisplayNameOf(nint pidl, uint uFlags, out nint pName);

		[PreserveSig]
		int SetNameOf(
			nint hwnd,
			nint pidl,
			[MarshalAs(UnmanagedType.LPWStr)] string pszName,
			uint uFlags,
			out nint ppidlOut
		);
	}

	[ComImport]
	[Guid("000214e4-0000-0000-c000-000000000046")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IContextMenu {
		[PreserveSig]
		int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

		[PreserveSig]
		int InvokeCommand(in CmInvokeCommandInfoEx pici);

		[PreserveSig]
		int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax);
	}

	[ComImport]
	[Guid("000214f4-0000-0000-c000-000000000046")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IContextMenu2 {
		[PreserveSig]
		int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

		[PreserveSig]
		int InvokeCommand(in CmInvokeCommandInfoEx pici);

		[PreserveSig]
		int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax);

		[PreserveSig]
		int HandleMenuMsg(uint uMsg, nint wParam, nint lParam);
	}

	[ComImport]
	[Guid("BCFCE0A0-EC17-11d0-8D10-00A0C90F2719")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IContextMenu3 {
		[PreserveSig]
		int QueryContextMenu(nint hmenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);

		[PreserveSig]
		int InvokeCommand(in CmInvokeCommandInfoEx pici);

		[PreserveSig]
		int GetCommandString(nuint idCmd, uint uType, nint pReserved, nint pszName, uint cchMax);

		[PreserveSig]
		int HandleMenuMsg(uint uMsg, nint wParam, nint lParam);

		[PreserveSig]
		int HandleMenuMsg2(uint uMsg, nint wParam, nint lParam, out nint plResult);
	}
}
