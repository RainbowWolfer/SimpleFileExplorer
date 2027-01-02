using SimpleFileExplorer.Framework.FileOperations;
using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class ThisPcAndMtpTests {
	[Fact]
	public void ExplorerLocation_MtpScheme_RoundTripsEscapedPnpIdsAndBuildsHumanBreadcrumbs() {
		const string devId = @"\\?\usb#vid_18d1&pid_4ee1#4a071fdap00123#{6ac27878-a6fa-4155-ba85-f98f491d4f33}";
		MtpFileSystemProvider.Instance.SeedMetadataForTest(devId, "Pixel 9 Pro Fold", "s10001", "内部共享存储空间", "DEVICE");
		MtpFileSystemProvider.Instance.SeedMetadataForTest(devId, "Pixel 9 Pro Fold", "o42", "DCIM", "s10001");

		ExplorerLocation root1 = ExplorerLocation.CreateMtp(devId);
		ExplorerLocation root2 = ExplorerLocation.CreateMtp(devId, "DEVICE");
		Assert.Equal(root1, root2);
		Assert.True(root1.IsMtpLocation);
		Assert.True(root1.IsMtpDeviceRoot);
		Assert.Equal("Pixel 9 Pro Fold", root1.DisplayName);
		Assert.Equal("Pixel 9 Pro Fold", root1.GetSmartTabTitle());
		Assert.Equal(ExplorerLocation.ThisPc, root1.GetParent());

		ExplorerLocation dcim = ExplorerLocation.CreateMtp(devId, "o42");
		Assert.True(dcim.IsMtpLocation);
		Assert.False(dcim.IsMtpDeviceRoot);
		Assert.Equal("DCIM", dcim.DisplayName);
		Assert.Equal("Pixel 9 Pro Fold: DCIM", dcim.GetSmartTabTitle());

		string formatted = dcim.AddressText;
		Assert.StartsWith("mtp://", formatted, StringComparison.Ordinal);
		Assert.True(ExplorerLocation.TryParse(formatted, out ExplorerLocation parsed));
		Assert.Equal(dcim, parsed);

		Assert.Equal(ExplorerLocation.CreateMtp(devId, "s10001"), dcim.GetParent());

		IReadOnlyList<ExplorerBreadcrumbSegment> crumbs = dcim.GetBreadcrumbs();
		Assert.Equal(4, crumbs.Count);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Location_ThisPc, crumbs[0].Label);
		Assert.Equal("Pixel 9 Pro Fold", crumbs[1].Label);
		Assert.Equal("内部共享存储空间", crumbs[2].Label);
		Assert.Equal("DCIM", crumbs[3].Label);
		Assert.Equal(ExplorerLocation.ThisPc, crumbs[0].Location);
		Assert.Equal(root1, crumbs[1].Location);
		Assert.Equal(dcim, crumbs[3].Location);
	}

	[Fact]
	public void FileGroupingAndSorting_HandlesPortableDevicesSystemFoldersAndNewDriveColumns() {
		FileEntry sysFolder = new(
			Name: "桌面",
			FullPath: @"C:\Users\Test\Desktop",
			Extension: string.Empty,
			Kind: FileEntryKind.Directory,
			Attributes: FileAttributes.Directory,
			SizeBytes: -1,
			ModifiedTime: default,
			CreatedTime: default
		);
		FileEntry cDrive = new(
			Name: "Windows 11 (C:)",
			FullPath: @"C:\",
			Extension: string.Empty,
			Kind: FileEntryKind.Drive,
			Attributes: FileAttributes.Directory,
			SizeBytes: 2_000_000_000_000L,
			ModifiedTime: default,
			CreatedTime: default,
			DriveFreeBytes: 250_000_000_000L,
			DriveKind: DriveKind.Fixed,
			DriveFormat: "NTFS",
			IsDriveOnline: true,
			DriveVolumeSerial: "C583-5530",
			DriveClusterSizeBytes: 4096
		);
		FileEntry dDrive = new(
			Name: "SSD1 (D:)",
			FullPath: @"D:\",
			Extension: string.Empty,
			Kind: FileEntryKind.Drive,
			Attributes: FileAttributes.Directory,
			SizeBytes: 1_000_000_000_000L,
			ModifiedTime: default,
			CreatedTime: default,
			DriveFreeBytes: 700_000_000_000L,
			DriveKind: DriveKind.Fixed,
			DriveFormat: "exFAT",
			IsDriveOnline: true,
			DriveVolumeSerial: "988B-6134",
			DriveClusterSizeBytes: 131072
		);
		FileEntry phone = new(
			Name: "Pixel 9 Pro Fold",
			FullPath: ExplorerLocation.FormatMtpVirtualPath("usb-pixel", string.Empty),
			Extension: string.Empty,
			Kind: FileEntryKind.Drive,
			Attributes: FileAttributes.Directory,
			SizeBytes: -1,
			ModifiedTime: default,
			CreatedTime: default,
			DriveFreeBytes: -1,
			DriveKind: DriveKind.PortableDevice,
			DriveFormat: "移动电话",
			IsDriveOnline: true
		);
		FileEntry netDrive = new(
			Name: @"McpTestBench (\\192.168.31.44) (Z:)",
			FullPath: @"Z:\",
			Extension: string.Empty,
			Kind: FileEntryKind.Drive,
			Attributes: FileAttributes.Directory,
			SizeBytes: -1,
			ModifiedTime: default,
			CreatedTime: default,
			DriveFreeBytes: -1,
			DriveKind: DriveKind.Network,
			DriveFormat: string.Empty,
			IsDriveOnline: true,
			IsDriveSpaceUnchecked: true
		);

		FileEntry[] entries = [netDrive, phone, dDrive, cDrive, sysFolder];
		FileEntryGroupSection[] sections = FileGroupingEngine.SortAndGroupInPlace(
			entries,
			new FileGroupOptions(FileGroupBy.DriveType, Ascending: true),
			new FileEntryComparer(FileSortOptions.Default),
			collapsedGroupKeys: null,
			nowLocal: DateTime.Now
		);

		Assert.Equal(4, sections.Length);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Drive_Folders, sections[0].Title);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Drive_DevicesAndDrives, sections[1].Title);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Drive_PortableDevices, sections[2].Title);
		Assert.Equal(SimpleFileExplorer.Strings.AppStrings.Group_Drive_NetworkLocations, sections[3].Title);

		// 按已用空间降序：C: (1.75TB) 排在 D: (0.3TB) 前面
		FileEntry[] byUsed = [dDrive, cDrive];
		Array.Sort(byUsed, new FileEntryComparer(new FileSortOptions(FileSortColumn.DriveUsedSpace, Ascending: false)));
		Assert.Equal(@"C:\", byUsed[0].FullPath);

		// 按已用百分比降序：C: (87.5%) 排在 D: (30%) 前面
		FileEntry[] byPct = [dDrive, cDrive];
		Array.Sort(byPct, new FileEntryComparer(new FileSortOptions(FileSortColumn.DriveUsedPercent, Ascending: false)));
		Assert.Equal(@"C:\", byPct[0].FullPath);

		// 按簇大小降序：D: (128 KB) 排在 C: (4 KB) 前面
		FileEntry[] byCluster = [cDrive, dDrive];
		Array.Sort(byCluster, new FileEntryComparer(new FileSortOptions(FileSortColumn.DriveClusterSize, Ascending: false)));
		Assert.Equal(@"D:\", byCluster[0].FullPath);

		// 按卷序列号升序：988B-6134 排在 C583-5530 前面
		FileEntry[] bySerial = [cDrive, dDrive];
		Array.Sort(bySerial, new FileEntryComparer(new FileSortOptions(FileSortColumn.DriveVolumeSerial, Ascending: true)));
		Assert.Equal(@"D:\", bySerial[0].FullPath);

		// 按文件系统升序：exFAT 排在 NTFS 前面
		FileEntry[] byFs = [cDrive, dDrive];
		Array.Sort(byFs, new FileEntryComparer(new FileSortOptions(FileSortColumn.DriveFileSystem, Ascending: true)));
		Assert.Equal(@"D:\", byFs[0].FullPath);
	}

	[Fact]
	public void ThisPcOptions_AllDefaultToFalse_AndExtraColumnsDefaultHidden() {
		AppSettingsModel fresh = new();
		Assert.False(fresh.ThisPcShowSystemFoldersInView);
		Assert.False(fresh.ThisPcSkipNetworkDriveSpaceProbe);
		Assert.False(fresh.ThisPcShowVolumeSerial);
		Assert.False(fresh.ThisPcShowUsedPercentage);
		Assert.False(fresh.ThisPcShowClusterSize);
		Assert.False(fresh.ThisPcLargeTilesMode);
		Assert.False(fresh.ThisPcShowTotalStorageInStatusBar);

		AppSettingsModel modified = new() {
			ThisPcShowSystemFoldersInView = true,
			ThisPcSkipNetworkDriveSpaceProbe = true,
			ThisPcShowVolumeSerial = true,
			ThisPcShowUsedPercentage = true,
			ThisPcShowClusterSize = true,
			ThisPcLargeTilesMode = true,
			ThisPcShowTotalStorageInStatusBar = true,
		};
		AppSettingsModel copy = new();
		copy.CopyFrom(modified);
		Assert.True(copy.ThisPcShowSystemFoldersInView);
		Assert.True(copy.ThisPcSkipNetworkDriveSpaceProbe);
		Assert.True(copy.ThisPcShowVolumeSerial);
		Assert.True(copy.ThisPcShowUsedPercentage);
		Assert.True(copy.ThisPcShowClusterSize);
		Assert.True(copy.ThisPcLargeTilesMode);
		Assert.True(copy.ThisPcShowTotalStorageInStatusBar);

		DetailsColumnLayout layout = new();
		layout.SetColumnMode(DetailsColumnMode.ThisPc);
		DetailsColumnKind[] extraKinds = [
			DetailsColumnKind.DriveUsedSpace,
			DetailsColumnKind.DriveUsedPercent,
			DetailsColumnKind.DriveFileSystem,
			DetailsColumnKind.DriveVolumeSerial,
			DetailsColumnKind.DriveClusterSize,
		];
		foreach (DetailsColumnKind kind in extraKinds) {
			DetailsColumnDefinition? def = layout.ActiveAllColumns.FirstOrDefault(c => c.Kind == kind);
			Assert.NotNull(def);
			Assert.False(def.DefaultIsVisible);
			Assert.False(def.IsVisible);
		}
	}

	[Fact]
	public void BuildThisPcStatusSummaryText_RespectsTotalStorageToggle() {
		AppSettingsModel model = AppSettingsService.Instance.Model;
		bool prevFlag = model.ThisPcShowTotalStorageInStatusBar;
		try {
			FileEntry[] drives = [
				new FileEntry(
					Name: "C:",
					FullPath: @"C:\",
					Extension: string.Empty,
					Kind: FileEntryKind.Drive,
					Attributes: FileAttributes.Directory,
					SizeBytes: 1_000_000_000_000L,
					ModifiedTime: default,
					CreatedTime: default,
					DriveFreeBytes: 250_000_000_000L,
					DriveKind: DriveKind.Fixed,
					DriveFormat: "NTFS",
					IsDriveOnline: true
				),
				new FileEntry(
					Name: "Z:",
					FullPath: @"Z:\",
					Extension: string.Empty,
					Kind: FileEntryKind.Drive,
					Attributes: FileAttributes.Directory,
					SizeBytes: 500_000_000_000L,
					ModifiedTime: default,
					CreatedTime: default,
					DriveFreeBytes: 100_000_000_000L,
					DriveKind: DriveKind.Network,
					DriveFormat: "NTFS",
					IsDriveOnline: true
				),
			];

			model.ThisPcShowTotalStorageInStatusBar = false;
			string offText = MainWindowViewModel.BuildThisPcStatusSummaryText(drives);
			Assert.Equal(SimpleFileExplorer.Strings.LocalizationManager.FormatText(SimpleFileExplorer.Strings.AppStrings.ThisPcStatus_DrivesCountFormat, 2), offText);

			model.ThisPcShowTotalStorageInStatusBar = true;
			string onText = MainWindowViewModel.BuildThisPcStatusSummaryText(drives);
			Assert.Contains("All local disks:", onText);
			Assert.Contains("used", onText);
			Assert.Contains("free (25%)", onText);
		} finally {
			model.ThisPcShowTotalStorageInStatusBar = prevFlag;
		}
	}

	[Fact]
	public async Task LocalAndMtpProviders_PopulateSerialClusterAndRouteMtpSafely() {
		ExplorerLocation mtpLoc = ExplorerLocation.CreateMtp("test-dev", "s10001");
		IFileSystemProvider? resolved = FileSystemService.Instance.ResolveProvider(mtpLoc);
		Assert.Same(MtpFileSystemProvider.Instance, resolved);

		// 枚举便携设备在无设备/有设备环境下均不得抛出异常
		IReadOnlyList<FileEntry> portables = await MtpFileSystemProvider.Instance.EnumerateConnectedDevicesAsync(timeoutMilliseconds: 1500);
		Assert.NotNull(portables);

		// 本地 C:\ 驱动器应能采集到 XXXX-XXXX 格式卷序列号与正整数簇大小
		DirectoryLoadResult thisPcRes = await FileSystemService.Instance.LoadDirectoryAsync(ExplorerLocation.ThisPc);
		Assert.True(thisPcRes.IsSuccess);
		FileEntry cDrive = thisPcRes.Entries.FirstOrDefault(e => string.Equals(e.FullPath, @"C:\", StringComparison.OrdinalIgnoreCase));
		Assert.Equal(@"C:\", cDrive.FullPath);
		Assert.Matches(new Regex("^[0-9A-F]{4}-[0-9A-F]{4}$"), cDrive.DriveVolumeSerial);
		Assert.True(cDrive.DriveClusterSizeBytes > 0);

		// 对抗边界：拖放目标为 MTP 设备根必须拒绝，存储卷/子目录允许 Copy
		DataObject dropData = new(DataFormats.FileDrop, new[] { @"C:\Windows\notepad.exe" });
		DragDropEffects rootDrop = ExplorerDropHelper.ResolveDropEffect(
			dropData,
			DragDropKeyStates.None,
			DragDropEffects.Copy | DragDropEffects.Move,
			ExplorerLocation.FormatMtpVirtualPath("test-dev", string.Empty),
			out List<string> rootPaths
		);
		Assert.Equal(DragDropEffects.None, rootDrop);
		Assert.Empty(rootPaths);

		DragDropEffects folderDrop = ExplorerDropHelper.ResolveDropEffect(
			dropData,
			DragDropKeyStates.None,
			DragDropEffects.Copy | DragDropEffects.Move,
			ExplorerLocation.FormatMtpVirtualPath("test-dev", "s10001"),
			out List<string> folderPaths
		);
		Assert.Equal(DragDropEffects.Copy, folderDrop);
		Assert.Single(folderPaths);
	}
}
