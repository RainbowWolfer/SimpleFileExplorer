using SimpleFileExplorer.Framework.FileSystem;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFileExplorer.Framework.FileOperations;

internal static class ShellFileOperationNative {
	public static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
	public static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
	public static readonly Guid IidIFileOperation = new("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");

	public const uint SigdnDesktopAbsoluteParsing = 0x80028000;
	public const uint SigdnFileSysPath = 0x80058000;

	// FILEOP_FLAGS + FOFX_* (shobjidl_core.h)
	public const uint FofSilent = 0x00000004;
	public const uint FofRenameOnCollision = 0x00000008;
	public const uint FofNoConfirmation = 0x00000010;
	public const uint FofAllowUndo = 0x00000040;
	public const uint FofNoConfirmMkdir = 0x00000200;
	public const uint FofNoErrorUi = 0x00000400;
	public const uint FofWantNukeWarning = 0x00004000;

	public const uint FofxShowElevationPrompt = 0x00040000;
	public const uint FofxRecycleOnDelete = 0x00080000;
	public const uint FofxPreserveFileExtensions = 0x00200000;
	public const uint FofxAddUndoRecord = 0x20000000;

	// 常见用户取消 HRESULT
	public const int HrErrorCancelled = unchecked((int)0x800704C7);
	public const int HrCopyEngineUserCancelled = unchecked((int)0x80270000);

	// SHChangeNotify 事件常量
	public const int ShcneCreate = 0x00000002;
	public const int ShcneDelete = 0x00000004;
	public const int ShcneMkdir = 0x00000008;
	public const int ShcneUpdatedir = 0x00001000;
	public const uint ShcnfPathW = 0x0005;

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	public static extern int SHCreateItemFromParsingName(
		string pszPath,
		nint pbc,
		in Guid riid,
		[MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv
	);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	public static extern void SHChangeNotify(
		int wEventId,
		uint uFlags,
		[MarshalAs(UnmanagedType.LPWStr)] string? dwItem1,
		[MarshalAs(UnmanagedType.LPWStr)] string? dwItem2
	);

	[DllImport("ole32.dll", ExactSpelling = true)]
	public static extern int CoCreateInstance(
		in Guid rclsid,
		nint pUnkOuter,
		uint dwClsContext,
		in Guid riid,
		[MarshalAs(UnmanagedType.Interface)] out IFileOperation? ppv
	);

	[DllImport("ole32.dll", ExactSpelling = true)]
	private static extern void CoFreeUnusedLibrariesEx(uint dwUnloadDelay, uint dwReserved);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool PeekMessageW(
		out NativeMsg lpMsg,
		nint hWnd,
		uint wMsgFilterMin,
		uint wMsgFilterMax,
		uint wRemoveMsg
	);

	[DllImport("user32.dll", ExactSpelling = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool TranslateMessage(in NativeMsg lpMsg);

	[DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
	private static extern nint DispatchMessageW(in NativeMsg lpMsg);

	private const uint PmRemove = 0x0001;

	[StructLayout(LayoutKind.Sequential)]
	private struct NativeMsg {
		public nint hwnd;
		public uint message;
		public nuint wParam;
		public nint lParam;
		public uint time;
		public int ptX;
		public int ptY;
	}

	public const uint ClsctxInprocServer = 0x1;

	public static bool IsCancelledHResult(int hr) {
		return hr is HrErrorCancelled or HrCopyEngineUserCancelled;
	}

	public static string NormalizeForShellParsing(string path) {
		if (string.IsNullOrWhiteSpace(path)) {
			return string.Empty;
		}
		if (path.StartsWith("::", StringComparison.Ordinal)) {
			return path;
		}
		string normalized = ExplorerLocation.NormalizeLocalPath(path);
		if (normalized.Length >= 248 && !normalized.StartsWith(@"\\?\", StringComparison.Ordinal)) {
			return Win32FileSystemNative.ToExtendedLengthPath(normalized);
		}
		return normalized;
	}

	public static IShellItem? TryCreateShellItem(string path, out int hr) {
		string parsingPath = NormalizeForShellParsing(path);
		hr = SHCreateItemFromParsingName(parsingPath, 0, in IidIShellItem, out IShellItem? item);
		return hr >= 0 ? item : null;
	}

	public static string? TryGetShellItemString(IShellItem? item, uint sigdn) {
		if (item is null) {
			return null;
		}
		int hr = item.GetDisplayName(sigdn, out nint ptr);
		if (hr < 0 || ptr == 0) {
			return null;
		}
		try {
			string? raw = Marshal.PtrToStringUni(ptr);
			if (string.IsNullOrEmpty(raw)) {
				return null;
			}
			if (sigdn == SigdnFileSysPath && !raw.StartsWith("::", StringComparison.Ordinal)) {
				return ExplorerLocation.NormalizeLocalPath(raw);
			}
			return raw;
		} finally {
			Marshal.FreeCoTaskMem(ptr);
		}
	}

	public static void SafeReleaseCom(object? comObj) {
		if (comObj is not null && Marshal.IsComObject(comObj)) {
			try {
				_ = Marshal.FinalReleaseComObject(comObj);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
			}
		}
	}

	private static void DrainCurrentThreadMessageQueue() {
		try {
			int guard = 0;
			while (guard++ < 512 && PeekMessageW(out NativeMsg msg, 0, 0, 0, PmRemove)) {
				_ = TranslateMessage(in msg);
				_ = DispatchMessageW(in msg);
			}
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
	}

	private static void TeardownStaComStateBeforeThreadExit() {
		ExplorerSelfHandleCoordinator.ResetProcessCurrentDirectoryToBase();
		DrainCurrentThreadMessageQueue();
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		DrainCurrentThreadMessageQueue();
		try {
			CoFreeUnusedLibrariesEx(0, 0);
		} catch (Exception ex) {
			Debug.WriteLine(ex);
		}
		DrainCurrentThreadMessageQueue();
	}

	/// <summary>
	/// 在独立 STA 线程中执行 <see cref="IFileOperation"/>，既满足 Shell COM 单元线程契约，又避免长耗时文件操作阻塞 WPF 主界面消息泵；
	/// 线程退出前在存活 STA 单元内完整排空消息队列、终结残留 RCW 并卸载空闲进程内外壳扩展，彻底杜绝复制/移动后 STA 对象孤儿化锁死目录。
	/// </summary>
	public static Task<T> RunOnStaAsync<T>(Func<T> action) {
		TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		Thread thread = new(() => {
			try {
				T result = action();
				TeardownStaComStateBeforeThreadExit();
				tcs.SetResult(result);
			} catch (Exception ex) {
				Debug.WriteLine(ex);
				TeardownStaComStateBeforeThreadExit();
				tcs.SetException(ex);
			}
		}) {
			IsBackground = true,
			Name = "SFE-FileOp-STA",
		};
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		return tcs.Task;
	}

	[ComImport]
	[Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IShellItem {
		[PreserveSig]
		int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);

		[PreserveSig]
		int GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);

		[PreserveSig]
		int GetDisplayName(uint sigdnName, out nint ppszName);

		[PreserveSig]
		int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

		[PreserveSig]
		int Compare([MarshalAs(UnmanagedType.Interface)] IShellItem? psi, uint hint, out int piOrder);
	}

	[ComImport]
	[Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IFileOperationProgressSink {
		[PreserveSig]
		int StartOperations();

		[PreserveSig]
		int FinishOperations(int hrResult);

		[PreserveSig]
		int PreRenameItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiItem,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName
		);

		[PreserveSig]
		int PostRenameItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiItem,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName,
			int hrRename,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiNewlyCreated
		);

		[PreserveSig]
		int PreMoveItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiItem,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiDestinationFolder,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName
		);

		[PreserveSig]
		int PostMoveItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiItem,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiDestinationFolder,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName,
			int hrMove,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiNewlyCreated
		);

		[PreserveSig]
		int PreCopyItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiItem,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiDestinationFolder,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName
		);

		[PreserveSig]
		int PostCopyItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiItem,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiDestinationFolder,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName,
			int hrCopy,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiNewlyCreated
		);

		[PreserveSig]
		int PreDeleteItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiItem
		);

		[PreserveSig]
		int PostDeleteItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiItem,
			int hrDelete,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiNewlyCreated
		);

		[PreserveSig]
		int PreNewItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiDestinationFolder,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName
		);

		[PreserveSig]
		int PostNewItem(
			uint dwFlags,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiDestinationFolder,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName,
			uint dwFileAttributes,
			int hrNew,
			[MarshalAs(UnmanagedType.Interface)] IShellItem? psiNewItem
		);

		[PreserveSig]
		int UpdateProgress(uint iWorkTotal, uint iWorkSoFar);

		[PreserveSig]
		int ResetTimer();

		[PreserveSig]
		int PauseTimer();

		[PreserveSig]
		int ResumeTimer();
	}

	[ComImport]
	[Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IFileOperation {
		[PreserveSig]
		int Advise([MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink pfops, out uint pdwCookie);

		[PreserveSig]
		int Unadvise(uint dwCookie);

		[PreserveSig]
		int SetOperationFlags(uint dwOperationFlags);

		[PreserveSig]
		int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);

		[PreserveSig]
		int SetProgressDialog(nint popd);

		[PreserveSig]
		int SetProperties(nint pproparray);

		[PreserveSig]
		int SetOwnerWindow(nint hwndOwner);

		[PreserveSig]
		int ApplyPropertiesToItem([MarshalAs(UnmanagedType.Interface)] IShellItem psiItem);

		[PreserveSig]
		int ApplyPropertiesToItems(nint punkItems);

		[PreserveSig]
		int RenameItem(
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiItem,
			[MarshalAs(UnmanagedType.LPWStr)] string pszNewName,
			[MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink? pfopsItem
		);

		[PreserveSig]
		int RenameItems(
			nint pUnkItems,
			[MarshalAs(UnmanagedType.LPWStr)] string pszNewName
		);

		[PreserveSig]
		int MoveItem(
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiItem,
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszNewName,
			[MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink? pfopsItem
		);

		[PreserveSig]
		int MoveItems(
			nint punkItems,
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder
		);

		[PreserveSig]
		int CopyItem(
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiItem,
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName,
			[MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink? pfopsItem
		);

		[PreserveSig]
		int CopyItems(
			nint punkItems,
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder
		);

		[PreserveSig]
		int DeleteItem(
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiItem,
			[MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink? pfopsItem
		);

		[PreserveSig]
		int DeleteItems(nint punkItems);

		[PreserveSig]
		int NewItem(
			[MarshalAs(UnmanagedType.Interface)] IShellItem psiDestinationFolder,
			uint dwFileAttributes,
			[MarshalAs(UnmanagedType.LPWStr)] string pszName,
			[MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName,
			[MarshalAs(UnmanagedType.Interface)] IFileOperationProgressSink? pfopsItem
		);

		[PreserveSig]
		int PerformOperations();

		[PreserveSig]
		int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
	}

	/// <summary>
	/// 绑定到具体源路径的单项操作进度监听器，精确捕获重命名/同名自动改名/放入回收站后的真实产物句柄，
	/// 并在每次回调返回前同步彻底释放 CLR 封送生成的 <see cref="IShellItem"/> RCW，防止目录递归复制时产生孤儿 COM 句柄。
	/// </summary>
	public sealed class SingleItemProgressSink : IFileOperationProgressSink {
		private bool hasCapturedTopLevelResult;

		public string SourcePath { get; }

		public int ItemHResult { get; private set; }

		public string? CreatedFileSystemPath { get; private set; }

		public string? CreatedParsingName { get; private set; }

		public SingleItemProgressSink(string sourcePath) {
			SourcePath = sourcePath;
		}

		public int StartOperations() => 0;

		public int FinishOperations(int hrResult) => 0;

		public int PreRenameItem(uint dwFlags, IShellItem? psiItem, string? pszNewName) {
			SafeReleaseCom(psiItem);
			return 0;
		}

		public int PostRenameItem(uint dwFlags, IShellItem? psiItem, string? pszNewName, int hrRename, IShellItem? psiNewlyCreated) {
			try {
				CapturePostResultIfTopLevel(psiItem, hrRename, psiNewlyCreated);
				return 0;
			} finally {
				SafeReleaseCom(psiNewlyCreated);
				SafeReleaseCom(psiItem);
			}
		}

		public int PreMoveItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName) {
			SafeReleaseCom(psiDestinationFolder);
			SafeReleaseCom(psiItem);
			return 0;
		}

		public int PostMoveItem(
			uint dwFlags,
			IShellItem? psiItem,
			IShellItem? psiDestinationFolder,
			string? pszNewName,
			int hrMove,
			IShellItem? psiNewlyCreated
		) {
			try {
				CapturePostResultIfTopLevel(psiItem, hrMove, psiNewlyCreated);
				return 0;
			} finally {
				SafeReleaseCom(psiNewlyCreated);
				SafeReleaseCom(psiDestinationFolder);
				SafeReleaseCom(psiItem);
			}
		}

		public int PreCopyItem(uint dwFlags, IShellItem? psiItem, IShellItem? psiDestinationFolder, string? pszNewName) {
			SafeReleaseCom(psiDestinationFolder);
			SafeReleaseCom(psiItem);
			return 0;
		}

		public int PostCopyItem(
			uint dwFlags,
			IShellItem? psiItem,
			IShellItem? psiDestinationFolder,
			string? pszNewName,
			int hrCopy,
			IShellItem? psiNewlyCreated
		) {
			try {
				CapturePostResultIfTopLevel(psiItem, hrCopy, psiNewlyCreated);
				return 0;
			} finally {
				SafeReleaseCom(psiNewlyCreated);
				SafeReleaseCom(psiDestinationFolder);
				SafeReleaseCom(psiItem);
			}
		}

		public int PreDeleteItem(uint dwFlags, IShellItem? psiItem) {
			SafeReleaseCom(psiItem);
			return 0;
		}

		public int PostDeleteItem(uint dwFlags, IShellItem? psiItem, int hrDelete, IShellItem? psiNewlyCreated) {
			try {
				CapturePostResultIfTopLevel(psiItem, hrDelete, psiNewlyCreated);
				return 0;
			} finally {
				SafeReleaseCom(psiNewlyCreated);
				SafeReleaseCom(psiItem);
			}
		}

		public int PreNewItem(uint dwFlags, IShellItem? psiDestinationFolder, string? pszNewName) {
			SafeReleaseCom(psiDestinationFolder);
			return 0;
		}

		public int PostNewItem(
			uint dwFlags,
			IShellItem? psiDestinationFolder,
			string? pszNewName,
			string? pszTemplateName,
			uint dwFileAttributes,
			int hrNew,
			IShellItem? psiNewItem
		) {
			SafeReleaseCom(psiNewItem);
			SafeReleaseCom(psiDestinationFolder);
			return 0;
		}

		private void CapturePostResultIfTopLevel(IShellItem? psiItem, int hrOperation, IShellItem? psiNewlyCreated) {
			if (!MatchesTopLevelSource(psiItem, out bool exactMatch)) {
				return;
			}

			if (exactMatch) {
				hasCapturedTopLevelResult = true;
			}

			ItemHResult = hrOperation;
			if (hrOperation >= 0 && psiNewlyCreated is not null) {
				CreatedFileSystemPath = TryGetShellItemString(psiNewlyCreated, SigdnFileSysPath);
				CreatedParsingName = TryGetShellItemString(psiNewlyCreated, SigdnDesktopAbsoluteParsing);
			}
		}

		private bool MatchesTopLevelSource(IShellItem? psiItem, out bool exactMatch) {
			exactMatch = false;
			if (psiItem is null || string.IsNullOrEmpty(SourcePath)) {
				return !hasCapturedTopLevelResult;
			}

			string? callbackFileSysPath = TryGetShellItemString(psiItem, SigdnFileSysPath);
			if (!string.IsNullOrEmpty(callbackFileSysPath)) {
				if (string.Equals(callbackFileSysPath, SourcePath, StringComparison.OrdinalIgnoreCase)) {
					exactMatch = true;
					return true;
				}
				if (ExplorerSelfHandleCoordinator.IsSameOrDescendantPath(callbackFileSysPath, SourcePath)) {
					// 目录递归复制/移动/删除期间的子文件或子目录回调，绝不能覆盖顶层目标产物路径
					return false;
				}
			}

			string? callbackParsing = TryGetShellItemString(psiItem, SigdnDesktopAbsoluteParsing);
			if (!string.IsNullOrEmpty(callbackParsing)
				&& string.Equals(callbackParsing, SourcePath, StringComparison.OrdinalIgnoreCase)) {
				exactMatch = true;
				return true;
			}

			return !hasCapturedTopLevelResult;
		}

		public int UpdateProgress(uint iWorkTotal, uint iWorkSoFar) => 0;

		public int ResetTimer() => 0;

		public int PauseTimer() => 0;

		public int ResumeTimer() => 0;
	}
}
