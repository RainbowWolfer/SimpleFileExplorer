using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace SimpleFileExplorer.Framework.FileSystem;

/// <summary>
/// Windows Portable Devices (WPD / MTP) 原生 COM 互操作声明。
/// 全部采用 Free-Threaded Marshaler (<c>CLSID_PortableDeviceFTM</c>) 与零异常 <c>[PreserveSig]</c> 读取，
/// 避免枚举手机大目录时因可选属性缺失触发大量 COMException。
/// </summary>
internal static class WpdComNative {
	public const string DeviceObjectId = "DEVICE";
	public const uint StgmRead = 0x00000000;
	public const uint PortableDeviceDeleteNoRecursion = 0;
	public const uint PortableDeviceDeleteWithRecursion = 1;

	public const uint WpdDeviceTypeGeneric = 0;
	public const uint WpdDeviceTypeCamera = 1;
	public const uint WpdDeviceTypeMediaPlayer = 2;
	public const uint WpdDeviceTypePhone = 3;
	public const uint WpdDeviceTypeVideo = 4;
	public const uint WpdDeviceTypePersonalInformationManager = 5;
	public const uint WpdDeviceTypeAudioRecorder = 6;

	public static readonly Guid ClsidPortableDeviceManager = new("0af10cec-2ecd-4b92-9581-34f6ae0637f3");
	public static readonly Guid ClsidPortableDeviceFtm = new("f7c0039a-4762-488a-b4b3-760ef9a1ba9b");
	public static readonly Guid ClsidPortableDeviceValues = new("0c15d503-d017-47ce-9016-7b3f978721cc");
	public static readonly Guid ClsidPortableDeviceKeyCollection = new("de2d022d-2480-43be-97f0-d1fa2cf98f4f");
	public static readonly Guid ClsidPortableDevicePropVariantCollection = new("08a99e2f-6d6d-4b80-af5a-baf2bcbe4cb9");

	public static readonly Guid ContentTypeFunctionalObject = new(0x99ED0160, 0x17FF, 0x4C44, 0x9D, 0x98, 0x1D, 0x7A, 0x6F, 0x94, 0x19, 0x21);
	public static readonly Guid ContentTypeFolder = new(0x27E2E392, 0xA111, 0x48E0, 0xAB, 0x0C, 0xE1, 0x77, 0x05, 0xA0, 0x5F, 0x85);
	public static readonly Guid ContentTypeGenericFile = new(0x0085E0A6, 0x8D34, 0x45D7, 0xBC, 0x5C, 0x44, 0x7E, 0x59, 0xC7, 0x3D, 0x48);
	public static readonly Guid FunctionalCategoryStorage = new(0x23F05BBC, 0x15DE, 0x4C2A, 0xA5, 0x5B, 0xA9, 0xAF, 0x5C, 0xE4, 0x12, 0xEF);
	public static readonly Guid ObjectFormatUnspecified = new(0x30000000, 0xAE6C, 0x4804, 0x98, 0xBA, 0xC5, 0x7B, 0x46, 0x96, 0x5F, 0xE7);

	public static readonly PropertyKey ClientName = new(new Guid(0x204D9F0C, 0x2292, 0x4080, 0x9F, 0x42, 0x40, 0x66, 0x4E, 0x70, 0xF8, 0x59), 2);
	public static readonly PropertyKey ClientMajorVersion = new(new Guid(0x204D9F0C, 0x2292, 0x4080, 0x9F, 0x42, 0x40, 0x66, 0x4E, 0x70, 0xF8, 0x59), 3);
	public static readonly PropertyKey ClientMinorVersion = new(new Guid(0x204D9F0C, 0x2292, 0x4080, 0x9F, 0x42, 0x40, 0x66, 0x4E, 0x70, 0xF8, 0x59), 4);
	public static readonly PropertyKey ClientRevision = new(new Guid(0x204D9F0C, 0x2292, 0x4080, 0x9F, 0x42, 0x40, 0x66, 0x4E, 0x70, 0xF8, 0x59), 5);

	public static readonly PropertyKey ObjectId = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 2);
	public static readonly PropertyKey ObjectParentId = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 3);
	public static readonly PropertyKey ObjectName = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 4);
	public static readonly PropertyKey ObjectFormat = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 6);
	public static readonly PropertyKey ObjectContentType = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 7);
	public static readonly PropertyKey ObjectIsHidden = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 9);
	public static readonly PropertyKey ObjectIsSystem = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 10);
	public static readonly PropertyKey ObjectSize = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 11);
	public static readonly PropertyKey ObjectOriginalFileName = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 12);
	public static readonly PropertyKey ObjectDateCreated = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 18);
	public static readonly PropertyKey ObjectDateModified = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 19);
	public static readonly PropertyKey ObjectCanDelete = new(new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C), 26);

	public static readonly PropertyKey FunctionalObjectCategory = new(new Guid(0x8F052D93, 0xABCA, 0x4FC5, 0xA5, 0xAC, 0xB0, 0x1D, 0xF4, 0xDB, 0xE5, 0x98), 2);

	public static readonly PropertyKey StorageFileSystemType = new(new Guid(0x01A3057A, 0x74D6, 0x4E80, 0xBE, 0xA7, 0xDC, 0x4C, 0x21, 0x2C, 0xE5, 0x0A), 3);
	public static readonly PropertyKey StorageCapacity = new(new Guid(0x01A3057A, 0x74D6, 0x4E80, 0xBE, 0xA7, 0xDC, 0x4C, 0x21, 0x2C, 0xE5, 0x0A), 4);
	public static readonly PropertyKey StorageFreeSpaceInBytes = new(new Guid(0x01A3057A, 0x74D6, 0x4E80, 0xBE, 0xA7, 0xDC, 0x4C, 0x21, 0x2C, 0xE5, 0x0A), 5);
	public static readonly PropertyKey StorageDescription = new(new Guid(0x01A3057A, 0x74D6, 0x4E80, 0xBE, 0xA7, 0xDC, 0x4C, 0x21, 0x2C, 0xE5, 0x0A), 7);

	public static readonly PropertyKey DeviceModel = new(new Guid(0x26D4979A, 0xE643, 0x4626, 0x9E, 0x2B, 0x73, 0x6D, 0xC0, 0xC9, 0x2F, 0xDC), 8);
	public static readonly PropertyKey DeviceFriendlyName = new(new Guid(0x26D4979A, 0xE643, 0x4626, 0x9E, 0x2B, 0x73, 0x6D, 0xC0, 0xC9, 0x2F, 0xDC), 12);
	public static readonly PropertyKey DeviceType = new(new Guid(0x26D4979A, 0xE643, 0x4626, 0x9E, 0x2B, 0x73, 0x6D, 0xC0, 0xC9, 0x2F, 0xDC), 15);

	public static readonly PropertyKey ResourceDefault = new(new Guid(0xE81E79BE, 0x34F0, 0x41BF, 0xB5, 0x3F, 0xF1, 0xA0, 0x6A, 0xE8, 0x78, 0x42), 0);

	[StructLayout(LayoutKind.Sequential)]
	public struct PropertyKey {
		public Guid FmtId;
		public uint Pid;

		public PropertyKey(Guid fmtId, uint pid) {
			FmtId = fmtId;
			Pid = pid;
		}
	}

	[StructLayout(LayoutKind.Explicit, Size = 24)]
	public struct PropVariant {
		[FieldOffset(0)]
		public ushort Vt;

		[FieldOffset(8)]
		public double DoubleVal;

		[FieldOffset(8)]
		public long LongVal;

		[FieldOffset(8)]
		public ulong ULongVal;

		[FieldOffset(8)]
		public uint UIntVal;

		[FieldOffset(8)]
		public int IntVal;

		[FieldOffset(8)]
		public short BoolVal;

		[FieldOffset(8)]
		public nint PtrVal;
	}

	public const ushort VtEmpty = 0;
	public const ushort VtDate = 7;
	public const ushort VtBstr = 8;
	public const ushort VtLpwstr = 31;
	public const ushort VtFileTime = 64;

	[DllImport("ole32.dll", ExactSpelling = true)]
	public static extern int PropVariantClear(ref PropVariant pvar);

	public static IPortableDeviceManager CreateDeviceManager() {
		Type? type = Type.GetTypeFromCLSID(ClsidPortableDeviceManager, throwOnError: true);
		return (IPortableDeviceManager)Activator.CreateInstance(type!)!;
	}

	public static IPortableDevice CreatePortableDevice() {
		Type? type = Type.GetTypeFromCLSID(ClsidPortableDeviceFtm, throwOnError: true);
		return (IPortableDevice)Activator.CreateInstance(type!)!;
	}

	public static IPortableDeviceValues CreateValues() {
		Type? type = Type.GetTypeFromCLSID(ClsidPortableDeviceValues, throwOnError: true);
		return (IPortableDeviceValues)Activator.CreateInstance(type!)!;
	}

	public static IPortableDeviceKeyCollection CreateKeyCollection() {
		Type? type = Type.GetTypeFromCLSID(ClsidPortableDeviceKeyCollection, throwOnError: true);
		return (IPortableDeviceKeyCollection)Activator.CreateInstance(type!)!;
	}

	public static IPortableDevicePropVariantCollection CreatePropVariantCollection() {
		Type? type = Type.GetTypeFromCLSID(ClsidPortableDevicePropVariantCollection, throwOnError: true);
		return (IPortableDevicePropVariantCollection)Activator.CreateInstance(type!)!;
	}

	public static void SafeRelease(object? comObj) {
		if (comObj is not null && Marshal.IsComObject(comObj)) {
			try {
				_ = Marshal.ReleaseComObject(comObj);
			} catch {
				// 忽略释放阶段异常
			}
		}
	}

	public static string? TryGetString(IPortableDeviceValues values, in PropertyKey key) {
		int hr = values.GetStringValue(in key, out nint ptr);
		if (hr < 0 || ptr == 0) {
			return null;
		}
		try {
			return Marshal.PtrToStringUni(ptr);
		} finally {
			Marshal.FreeCoTaskMem(ptr);
		}
	}

	public static ulong? TryGetUInt64(IPortableDeviceValues values, in PropertyKey key) {
		int hr = values.GetUnsignedLargeIntegerValue(in key, out ulong value);
		return hr >= 0 ? value : null;
	}

	public static uint? TryGetUInt32(IPortableDeviceValues values, in PropertyKey key) {
		int hr = values.GetUnsignedIntegerValue(in key, out uint value);
		return hr >= 0 ? value : null;
	}

	public static bool? TryGetBool(IPortableDeviceValues values, in PropertyKey key) {
		int hr = values.GetBoolValue(in key, out int value);
		return hr >= 0 ? value != 0 : null;
	}

	public static Guid? TryGetGuid(IPortableDeviceValues values, in PropertyKey key) {
		int hr = values.GetGuidValue(in key, out Guid value);
		return hr >= 0 ? value : null;
	}

	public static DateTime TryGetDateTime(IPortableDeviceValues values, in PropertyKey key) {
		PropVariant pv = default;
		int hr = values.GetValue(in key, out pv);
		if (hr < 0) {
			return default;
		}
		try {
			if (pv.Vt == VtDate && !double.IsNaN(pv.DoubleVal) && pv.DoubleVal > 0) {
				return DateTime.FromOADate(pv.DoubleVal);
			}
			if (pv.Vt == VtFileTime && pv.LongVal > 0) {
				return DateTime.FromFileTime(pv.LongVal);
			}
			if ((pv.Vt == VtLpwstr || pv.Vt == VtBstr) && pv.PtrVal != 0) {
				string? raw = Marshal.PtrToStringUni(pv.PtrVal);
				if (!string.IsNullOrWhiteSpace(raw) && DateTime.TryParse(raw, out DateTime parsed)) {
					return parsed;
				}
			}
			return default;
		} catch {
			return default;
		} finally {
			_ = PropVariantClear(ref pv);
		}
	}

	[ComImport]
	[Guid("a1567595-4c2f-4574-a6fa-ecef917b9a40")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDeviceManager {
		[PreserveSig]
		int GetDevices(nint pPnPDeviceIDs, ref uint pcPnPDeviceIDs);

		[PreserveSig]
		int RefreshDeviceList();

		[PreserveSig]
		int GetDeviceFriendlyName(
			[MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID,
			nint pDeviceFriendlyName,
			ref uint pcchDeviceFriendlyName
		);

		[PreserveSig]
		int GetDeviceDescription(
			[MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID,
			nint pDeviceDescription,
			ref uint pcchDeviceDescription
		);

		[PreserveSig]
		int GetDeviceManufacturer(
			[MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID,
			nint pDeviceManufacturer,
			ref uint pcchDeviceManufacturer
		);

		[PreserveSig]
		int GetDeviceProperty(
			[MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID,
			[MarshalAs(UnmanagedType.LPWStr)] string pszDevicePropertyName,
			nint pData,
			ref uint pcbData,
			ref uint pdwType
		);

		[PreserveSig]
		int GetPrivateDevices(nint pPnPDeviceIDs, ref uint pcPnPDeviceIDs);
	}

	[ComImport]
	[Guid("625e2df8-6392-4cf0-9ad1-3cfa5f17775c")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDevice {
		[PreserveSig]
		int Open([MarshalAs(UnmanagedType.LPWStr)] string pszPnPDeviceID, IPortableDeviceValues? pClientInfo);

		[PreserveSig]
		int SendCommand(uint dwFlags, IPortableDeviceValues? pParameters, out IPortableDeviceValues ppResults);

		[PreserveSig]
		int Content(out IPortableDeviceContent ppContent);

		[PreserveSig]
		int Capabilities(out nint ppCapabilities);

		[PreserveSig]
		int Cancel();

		[PreserveSig]
		int Close();

		[PreserveSig]
		int Advise(uint dwFlags, nint pCallback, IPortableDeviceValues? pParameters, out nint ppszCookie);

		[PreserveSig]
		int Unadvise([MarshalAs(UnmanagedType.LPWStr)] string pszCookie);

		[PreserveSig]
		int GetPnPDeviceID(out nint ppszPnPDeviceID);
	}

	[ComImport]
	[Guid("6a96ed84-7c73-4480-9938-bf5af477d426")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDeviceContent {
		[PreserveSig]
		int EnumObjects(
			uint dwFlags,
			[MarshalAs(UnmanagedType.LPWStr)] string pszParentObjectID,
			IPortableDeviceValues? pFilter,
			out IEnumPortableDeviceObjectIDs ppEnum
		);

		[PreserveSig]
		int Properties(out IPortableDeviceProperties ppProperties);

		[PreserveSig]
		int Transfer(out IPortableDeviceResources ppResources);

		[PreserveSig]
		int CreateObjectWithPropertiesOnly(IPortableDeviceValues pValues, ref nint ppszObjectID);

		[PreserveSig]
		int CreateObjectWithPropertiesAndData(
			IPortableDeviceValues pValues,
			out IStream ppData,
			ref uint pdwOptimalWriteBufferSize,
			ref nint ppszCookie
		);

		[PreserveSig]
		int Delete(
			uint dwOptions,
			IPortableDevicePropVariantCollection pObjectIDs,
			nint ppResults
		);

		[PreserveSig]
		int GetObjectIDsFromPersistentUniqueIDs(
			IPortableDevicePropVariantCollection pPersistentUniqueIDs,
			out IPortableDevicePropVariantCollection ppObjectIDs
		);

		[PreserveSig]
		int Cancel();

		[PreserveSig]
		int Move(
			IPortableDevicePropVariantCollection pObjectIDs,
			[MarshalAs(UnmanagedType.LPWStr)] string pszDestinationFolderObjectID,
			nint ppResults
		);

		[PreserveSig]
		int Copy(
			IPortableDevicePropVariantCollection pObjectIDs,
			[MarshalAs(UnmanagedType.LPWStr)] string pszDestinationFolderObjectID,
			nint ppResults
		);
	}

	[ComImport]
	[Guid("10ece955-cf41-4728-bfa0-41eedf1bbf19")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IEnumPortableDeviceObjectIDs {
		[PreserveSig]
		int Next(uint cObjects, [In, Out] nint[] pObjIDs, out uint pcFetched);

		[PreserveSig]
		int Skip(uint cObjects);

		[PreserveSig]
		int Reset();

		[PreserveSig]
		int Clone(out IEnumPortableDeviceObjectIDs ppenum);

		[PreserveSig]
		int Cancel();
	}

	[ComImport]
	[Guid("7f6d695c-03df-4439-a809-59266beee3a6")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDeviceProperties {
		[PreserveSig]
		int GetSupportedProperties(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			out IPortableDeviceKeyCollection ppKeys
		);

		[PreserveSig]
		int GetPropertyAttributes(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			in PropertyKey Key,
			out IPortableDeviceValues ppAttributes
		);

		[PreserveSig]
		int GetValues(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			IPortableDeviceKeyCollection? pKeys,
			out IPortableDeviceValues ppValues
		);

		[PreserveSig]
		int SetValues(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			IPortableDeviceValues pValues,
			out IPortableDeviceValues ppResults
		);

		[PreserveSig]
		int Delete(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			IPortableDeviceKeyCollection pKeys
		);

		[PreserveSig]
		int Cancel();
	}

	[ComImport]
	[Guid("fd8878ac-d841-4d17-891c-e6829cdb6934")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDeviceResources {
		[PreserveSig]
		int GetSupportedResources(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			out IPortableDeviceKeyCollection ppKeys
		);

		[PreserveSig]
		int GetResourceAttributes(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			in PropertyKey Key,
			out IPortableDeviceValues ppResourceAttributes
		);

		[PreserveSig]
		int GetStream(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			in PropertyKey Key,
			uint dwMode,
			ref uint pdwOptimalBufferSize,
			out IStream ppStream
		);

		[PreserveSig]
		int Delete(
			[MarshalAs(UnmanagedType.LPWStr)] string pszObjectID,
			IPortableDeviceKeyCollection pKeys
		);

		[PreserveSig]
		int Cancel();

		[PreserveSig]
		int CreateResource(
			IPortableDeviceValues pResourceAttributes,
			out IStream ppData,
			ref uint pdwOptimalWriteBufferSize,
			ref nint ppszCookie
		);
	}

	[ComImport]
	[Guid("88e04db3-1012-4d64-9996-f703a950d3f4")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDeviceDataStream {
		// ISequentialStream
		[PreserveSig]
		int Read([Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] pv, int cb, nint pcbRead);

		[PreserveSig]
		int Write([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] pv, int cb, nint pcbWritten);

		// IStream
		[PreserveSig]
		int Seek(long dlibMove, int dwOrigin, nint plibNewPosition);

		[PreserveSig]
		int SetSize(long libNewSize);

		[PreserveSig]
		int CopyTo(IStream pstm, long cb, nint pcbRead, nint pcbWritten);

		[PreserveSig]
		int Commit(int grfCommitFlags);

		[PreserveSig]
		int Revert();

		[PreserveSig]
		int LockRegion(long libOffset, long cb, int dwLockType);

		[PreserveSig]
		int UnlockRegion(long libOffset, long cb, int dwLockType);

		[PreserveSig]
		int Stat(out STATSTG pstatstg, int grfStatFlag);

		[PreserveSig]
		int Clone(out IStream ppstm);

		// IPortableDeviceDataStream
		[PreserveSig]
		int GetObjectID(out nint ppszObjectID);

		[PreserveSig]
		int Cancel();
	}

	[ComImport]
	[Guid("6848f6f2-3155-4f86-b6f5-263eeeab3143")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDeviceValues {
		[PreserveSig]
		int GetCount(ref uint pcelt);

		[PreserveSig]
		int GetAt(uint index, ref PropertyKey pKey, ref PropVariant pValue);

		[PreserveSig]
		int SetValue(in PropertyKey key, in PropVariant pValue);

		[PreserveSig]
		int GetValue(in PropertyKey key, out PropVariant pValue);

		[PreserveSig]
		int SetStringValue(in PropertyKey key, [MarshalAs(UnmanagedType.LPWStr)] string value);

		[PreserveSig]
		int GetStringValue(in PropertyKey key, out nint pValue);

		[PreserveSig]
		int SetUnsignedIntegerValue(in PropertyKey key, uint value);

		[PreserveSig]
		int GetUnsignedIntegerValue(in PropertyKey key, out uint pValue);

		[PreserveSig]
		int SetSignedIntegerValue(in PropertyKey key, int value);

		[PreserveSig]
		int GetSignedIntegerValue(in PropertyKey key, out int pValue);

		[PreserveSig]
		int SetUnsignedLargeIntegerValue(in PropertyKey key, ulong value);

		[PreserveSig]
		int GetUnsignedLargeIntegerValue(in PropertyKey key, out ulong pValue);

		[PreserveSig]
		int SetSignedLargeIntegerValue(in PropertyKey key, long value);

		[PreserveSig]
		int GetSignedLargeIntegerValue(in PropertyKey key, out long pValue);

		[PreserveSig]
		int SetFloatValue(in PropertyKey key, float value);

		[PreserveSig]
		int GetFloatValue(in PropertyKey key, out float pValue);

		[PreserveSig]
		int SetErrorValue(in PropertyKey key, int value);

		[PreserveSig]
		int GetErrorValue(in PropertyKey key, out int pValue);

		[PreserveSig]
		int SetKeyValue(in PropertyKey key, in PropertyKey value);

		[PreserveSig]
		int GetKeyValue(in PropertyKey key, out PropertyKey pValue);

		[PreserveSig]
		int SetBoolValue(in PropertyKey key, int value);

		[PreserveSig]
		int GetBoolValue(in PropertyKey key, out int pValue);

		[PreserveSig]
		int SetIUnknownValue(in PropertyKey key, [MarshalAs(UnmanagedType.IUnknown)] object? pValue);

		[PreserveSig]
		int GetIUnknownValue(in PropertyKey key, [MarshalAs(UnmanagedType.IUnknown)] out object? ppValue);

		[PreserveSig]
		int SetGuidValue(in PropertyKey key, in Guid value);

		[PreserveSig]
		int GetGuidValue(in PropertyKey key, out Guid pValue);
	}

	[ComImport]
	[Guid("dada2357-e0ad-492e-98db-dd61c53ba353")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDeviceKeyCollection {
		[PreserveSig]
		int GetCount(ref uint pcElems);

		[PreserveSig]
		int GetAt(uint dwIndex, out PropertyKey pKey);

		[PreserveSig]
		int Add(in PropertyKey Key);

		[PreserveSig]
		int Clear();

		[PreserveSig]
		int RemoveAt(uint dwIndex);
	}

	[ComImport]
	[Guid("89b2e422-4f1b-4316-bcef-a44afea83eb3")]
	[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	public interface IPortableDevicePropVariantCollection {
		[PreserveSig]
		int GetCount(ref uint pcElems);

		[PreserveSig]
		int GetAt(uint dwIndex, out PropVariant pValue);

		[PreserveSig]
		int Add(in PropVariant pValue);

		[PreserveSig]
		int GetType(out ushort pvt);

		[PreserveSig]
		int ChangeType(ushort vt);

		[PreserveSig]
		int Clear();

		[PreserveSig]
		int RemoveAt(uint dwIndex);
	}
}
