using SimpleFileExplorer.Framework.FileSystem;
using SimpleFileExplorer.Framework.NtfsIndex;
using SimpleFileExplorer.Framework.Services;
using SimpleFileExplorer.ViewModels;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class NtfsMftIndexAndIpcTests {
	[Fact]
	public void NtfsMftNative_AppliesUsaFixupDecodesSignedDataRunsFiltersAdsAnd83ShortNames() {
		byte[] rawRec = new byte[1024];
		Span<byte> rec = rawRec;

		// 1. 构造带跨扇区 USA Fixup 的 1024 字节 NTFS FILE 记录头
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(0, 4), 0x454C4946U); // "FILE"
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(4, 2), 48); // UsaOffset = 48
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(6, 2), 3);  // UsaCount = 1 + 2 sectors
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(16, 2), 7); // SequenceNumber = 7
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(20, 2), 56); // FirstAttributeOffset = 56
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(22, 2), 0x0001); // IN_USE file

		// USA: seq=0xABCD, sector0 原尾字=0x1122, sector1 原尾字=0x3344
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(48, 2), 0xABCD);
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(50, 2), 0x1122);
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(52, 2), 0x3344);

		int cursor = 56;

		// 属性 1: $STANDARD_INFORMATION (0x10, Resident, 48B payload -> 72B total)
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor, 4), 0x10U);
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor + 4, 4), 72U);
		rec[cursor + 8] = 0; // Resident
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor + 16, 4), 48U);
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(cursor + 20, 2), 24);
		long expectedModFt = new DateTime(2026, 6, 15, 10, 30, 0, DateTimeKind.Utc).ToFileTimeUtc();
		BinaryPrimitives.WriteInt64LittleEndian(rec.Slice(cursor + 24 + 8, 8), expectedModFt);
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor + 24 + 32, 4), (uint)FileAttributes.Archive);
		cursor += 72;

		// 属性 2: $FILE_NAME DOS 8.3 短名 (Namespace = 2, "PROGRA~1.BIN", Parent = #30)
		cursor += WriteFileNameAttribute(rec.Slice(cursor), parentRecordIdx: 30, nameSpace: 2, "PROGRA~1.BIN");

		// 属性 3: $FILE_NAME Win32 长名 (Namespace = 1, "Program_Release_Package.bin", Parent = #30) -> 应覆盖同父目录 8.3 短名
		cursor += WriteFileNameAttribute(rec.Slice(cursor), parentRecordIdx: 30, nameSpace: 1, "Program_Release_Package.bin");

		// 属性 4: 主未命名非驻留 $DATA (0x80, NameLength=0, StartingVcn=0, RealSize=104,857,600)
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor, 4), 0x80U);
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor + 4, 4), 72U);
		rec[cursor + 8] = 1; // Non-resident
		rec[cursor + 9] = 0; // Unnamed primary stream
		BinaryPrimitives.WriteUInt64LittleEndian(rec.Slice(cursor + 16, 8), 0UL); // StartingVcn = 0
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(cursor + 32, 2), 64);
		BinaryPrimitives.WriteInt64LittleEndian(rec.Slice(cursor + 48, 8), 104_857_600L);
		cursor += 72;

		// 属性 5: 第二段碎片 $DATA (StartingVcn=256, RealSize=0) -> 绝不能把主大小冲成 0
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor, 4), 0x80U);
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor + 4, 4), 72U);
		rec[cursor + 8] = 1;
		rec[cursor + 9] = 0;
		BinaryPrimitives.WriteUInt64LittleEndian(rec.Slice(cursor + 16, 8), 256UL); // StartingVcn > 0
		BinaryPrimitives.WriteInt64LittleEndian(rec.Slice(cursor + 48, 8), 0L);
		cursor += 72;

		// 属性 6: 命名 ADS 备用数据流 ":Zone.Identifier" (NameLength=15, Resident 26B) -> 绝不能覆盖主大小
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor, 4), 0x80U);
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor + 4, 4), 56U);
		rec[cursor + 8] = 0; // Resident
		rec[cursor + 9] = 15; // Named ADS!
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor + 16, 4), 26U);
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(cursor + 20, 2), 24);
		cursor += 56;

		// 结束标记 0xFFFFFFFF
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(cursor, 4), 0xFFFFFFFFU);
		cursor += 8;
		BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(24, 4), (uint)cursor); // BytesInUse

		// 写入磁盘态 USA 扇区尾校验字
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(510, 2), 0xABCD);
		BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(1022, 2), 0xABCD);

		Assert.True(NtfsMftNative.ApplyUsaFixupInPlace(rec));
		Assert.Equal(0x1122, BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(510, 2)));
		Assert.Equal(0x3344, BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(1022, 2)));

		ParsedMftRecord parsed = new();
		Assert.True(NtfsMftNative.TryParseMftRecord(rec, recordIndex: 42, parsed));
		Assert.True(parsed.IsInUse);
		Assert.False(parsed.IsDirectory);
		Assert.Single(parsed.NameLinks);
		Assert.Equal("Program_Release_Package.bin", parsed.NameLinks[0].Name);
		Assert.True(parsed.HasPrimaryDataStreamSize);
		Assert.Equal(104_857_600L, parsed.PrimaryDataSizeBytes);

		// 2. 验证有符号正负跳转的 Data Runs 解码
		// Run 1: len=1B(16 clusters), off=2B(+0x0400 = 1024) -> header 0x21, 0x10, 0x00, 0x04
		// Run 2: len=1B(8 clusters), off=2B(-0x0100 = -256 -> 0xFF00) -> header 0x21, 0x08, 0x00, 0xFF -> LCN = 1024 - 256 = 768
		ReadOnlySpan<byte> runBytes = [0x21, 0x10, 0x00, 0x04, 0x21, 0x08, 0x00, 0xFF, 0x00];
		List<NtfsDataRun> runs = [];
		NtfsMftNative.DecodeDataRunsPayload(runBytes, initialVcn: 0, runs);
		Assert.Equal(2, runs.Count);
		Assert.Equal(new NtfsDataRun(0, 16, 1024), runs[0]);
		Assert.Equal(new NtfsDataRun(16, 8, 768), runs[1]);
	}

	[Fact]
	public void NtfsVolumeIndex_AggregatesFolderSizesHandlesExtensionRecordsAndAppliesLiveUsnDeltas() {
		using NtfsVolumeIndex vol = new('D');
		long nowFt = DateTime.UtcNow.ToFileTimeUtc();

		List<ParsedMftRecord> records = [
			// #5 根目录自指
			CreateSyntheticDirRecord(5, 5, ""),
			// #11 $Extend 系统孤儿目录及其内部元数据（不应计入用户目录树）
			CreateSyntheticDirRecord(11, 11, "$Extend"),
			CreateSyntheticFileRecord(28, 11, "$UsnJrnl", 99_000_000L, nowFt),
			// D:\Repos (#30) -> D:\Repos\SimpleFileExplorer (#31) + D:\Repos\Docs (#32)
			CreateSyntheticDirRecord(30, 5, "Repos"),
			CreateSyntheticDirRecord(31, 30, "SimpleFileExplorer"),
			CreateSyntheticDirRecord(32, 30, "Docs"),
			// 文件 #40 的主大小放在扩展记录 #41 中（模拟高度碎片化大文件的 $ATTRIBUTE_LIST）
			new ParsedMftRecord {
				RecordIndex = 40,
				BaseRecordIndex = 40,
				IsInUse = true,
				IsDirectory = false,
				HasStandardInfo = true,
				FileAttributes = (uint)FileAttributes.Normal,
				ModificationFileTime = nowFt,
				NameLinks = { new ParsedFileNameLink(31, 1, "CoreEngine.dll") },
			},
			new ParsedMftRecord {
				RecordIndex = 41,
				BaseRecordIndex = 40,
				IsInUse = true,
				HasPrimaryDataStreamSize = true,
				PrimaryDataSizeBytes = 2_000_000L,
			},
			CreateSyntheticFileRecord(42, 31, "MainWindow.xaml", 50_000L, nowFt),
			CreateSyntheticFileRecord(43, 32, "Guide.md", 10_000L, nowFt),
			CreateSyntheticFileRecord(44, 31, ".secret_token", 4_000L, nowFt, FileAttributes.Hidden),
		];

		vol.BuildFromSyntheticRecords(records);

		Dictionary<string, FolderSizeMetrics> childMap = new(StringComparer.OrdinalIgnoreCase);
		Assert.True(vol.TryQueryDirectoryAndChildFolderSizes(@"D:\Repos", childMap));

		// SimpleFileExplorer: 2,000,000 + 50,000 + 4,000 = 2,054,000 (3 files)
		Assert.Equal(2_054_000L, childMap[@"D:\Repos\SimpleFileExplorer"].TotalBytes);
		Assert.Equal(3L, childMap[@"D:\Repos\SimpleFileExplorer"].FileCount);

		// Docs: 10,000 (1 file)
		Assert.Equal(10_000L, childMap[@"D:\Repos\Docs"].TotalBytes);

		// Repos 汇总: 2,064,000 (4 files, 2 subdirs)，绝未混入 $Extend 的 99MB
		Assert.Equal(2_064_000L, childMap[@"D:\Repos"].TotalBytes);
		Assert.Equal(4L, childMap[@"D:\Repos"].FileCount);
		Assert.Equal(2L, childMap[@"D:\Repos"].SubdirectoryCount);

		// 模拟实时 USN 增量：
		// 1) 在 SimpleFileExplorer 下新建 100,000 字节文件 #45
		Assert.True(vol.ApplySingleUsnEvent(
			recIdx: 45,
			parentIdx: 31,
			reason: NtfsMftNative.UsnReasonFileCreate | NtfsMftNative.UsnReasonClose,
			usnAttributes: (uint)FileAttributes.Normal,
			fileName: "NewFeature.cs",
			overrideLiveSizeBytes: 100_000L,
			overrideModifiedFileTime: nowFt
		));
		Assert.True(vol.TryQuerySingleFolderSize(@"D:\Repos", out FolderSizeMetrics afterCreate));
		Assert.Equal(2_164_000L, afterCreate.TotalBytes);
		Assert.Equal(5L, afterCreate.FileCount);

		// 2) 文件 #45 扩容至 350,000 字节 (+250,000)
		Assert.True(vol.ApplySingleUsnEvent(
			recIdx: 45,
			parentIdx: 31,
			reason: NtfsMftNative.UsnReasonDataExtend | NtfsMftNative.UsnReasonClose,
			usnAttributes: (uint)FileAttributes.Normal,
			fileName: "NewFeature.cs",
			overrideLiveSizeBytes: 350_000L,
			overrideModifiedFileTime: nowFt
		));
		Assert.True(vol.TryQuerySingleFolderSize(@"D:\Repos", out FolderSizeMetrics afterExtend));
		Assert.Equal(2_414_000L, afterExtend.TotalBytes);

		// 3) 将文件 #45 从 SimpleFileExplorer (#31) 跨目录移动到 Docs (#32)
		Assert.True(vol.ApplySingleUsnEvent(
			recIdx: 45,
			parentIdx: 32,
			reason: NtfsMftNative.UsnReasonRenameNewName,
			usnAttributes: (uint)FileAttributes.Normal,
			fileName: "MovedFeature.cs",
			overrideLiveSizeBytes: 350_000L,
			overrideModifiedFileTime: nowFt
		));
		Assert.True(vol.TryQuerySingleFolderSize(@"D:\Repos\SimpleFileExplorer", out FolderSizeMetrics sfeAfterMove));
		Assert.True(vol.TryQuerySingleFolderSize(@"D:\Repos\Docs", out FolderSizeMetrics docsAfterMove));
		Assert.Equal(2_054_000L, sfeAfterMove.TotalBytes);
		Assert.Equal(360_000L, docsAfterMove.TotalBytes);

		// 4) 删除文件 #45 -> 大小精确回落至初始 2,064,000
		Assert.True(vol.ApplySingleUsnEvent(
			recIdx: 45,
			parentIdx: 32,
			reason: NtfsMftNative.UsnReasonFileDelete,
			usnAttributes: (uint)FileAttributes.Normal,
			fileName: "MovedFeature.cs"
		));
		Assert.True(vol.TryQuerySingleFolderSize(@"D:\Repos", out FolderSizeMetrics afterDelete));
		Assert.Equal(2_064_000L, afterDelete.TotalBytes);

		// 5) 验证毫秒子树搜索与隐藏文件可见性过滤
		Assert.True(vol.TrySearchSubtree(@"D:\Repos", new FileQueryMatcher("*"), includeHidden: false, includeProtectedSystem: false, maxResults: 100, out FileEntry[] visibleHits, out _, out _));
		Assert.DoesNotContain(visibleHits, e => e.Name == ".secret_token");
		Assert.DoesNotContain(visibleHits, e => e.Name == "Repos"); // 不包含搜索根自身

		Assert.True(vol.TrySearchSubtree(@"D:\Repos", new FileQueryMatcher("*secret*"), includeHidden: true, includeProtectedSystem: false, maxResults: 100, out FileEntry[] hiddenHits, out _, out _));
		Assert.Single(hiddenHits);
		Assert.Equal(@"D:\Repos\SimpleFileExplorer\.secret_token", hiddenHits[0].FullPath);
	}

	[Fact]
	public async Task NtfsIndexNamedPipeIpc_EndToEndZeroMsFolderSizesInstantSearchAndSeamlessWin32Fallback() {
		string sandbox = Path.Combine(Path.GetTempPath(), "SFE_M12_Ipc_" + Guid.NewGuid().ToString("N"));
		string subAlpha = Path.Combine(sandbox, "AlphaModule");
		_ = Directory.CreateDirectory(subAlpha);
		string realDiskFile = Path.Combine(subAlpha, "FallbackTarget.txt");
		await File.WriteAllTextAsync(realDiskFile, new string('X', 2048));

		string testPipeName = "SFE.M12.TestPipe." + Guid.NewGuid().ToString("N");
		bool origEnabled = AppSettingsService.Instance.Model.EnableNtfsMftIndex;

		using CancellationTokenSource serverCts = new();
		using NtfsIndexEngineCoordinator coordinator = new();

		// 挂载一个虚拟卷 X:\ 到协调器以测试真实命名管道二进制 RPC 闭环
		using NtfsVolumeIndex syntheticVol = new('X');
		long nowFt = DateTime.UtcNow.ToFileTimeUtc();
		syntheticVol.BuildFromSyntheticRecords([
			CreateSyntheticDirRecord(5, 5, ""),
			CreateSyntheticDirRecord(30, 5, "Workspace"),
			CreateSyntheticDirRecord(31, 30, "Engine"),
			CreateSyntheticFileRecord(40, 31, "InstantHit.slnx", 81920L, nowFt),
		]);
		coordinator.RegisterVolumeForTesting(syntheticVol);

		string pipeSddl = NtfsIndexerDaemonHost.BuildCrossIntegrityPipeSddl(NtfsIndexIpcProtocol.GetCurrentUserSidString());
		Assert.Contains("S:(ML;;NW;;;ME)", pipeSddl, StringComparison.Ordinal);

		Task pipeServerLoop = Task.Run(async () => {
			while (!serverCts.IsCancellationRequested) {
				using NamedPipeServerStream srv = NtfsIndexerDaemonHost.CreateCrossIntegrityServerPipe(
					testPipeName,
					pipeSddl
				);
				try {
					await srv.WaitForConnectionAsync(serverCts.Token);
					await coordinator.HandleClientStreamLoopAsync(srv, serverCts.Token);
				} catch (OperationCanceledException) {
					break;
				}
			}
		});

		try {
			NtfsIndexClientService.Instance.OverridePipeNameForTesting(testPipeName);
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = false;

			// 即使主界面尚未勾选启用 MFT 索引，打开设置页探测状态时也必须稳定保持连接且不被心跳误清空
			NtfsIndexerStatusSnapshot disabledProbe = await NtfsIndexClientService.Instance.RefreshStatusAsync();
			Assert.True(disabledProbe.IsConnected);
			Assert.False(NtfsIndexClientService.Instance.IsConnectedAndActive);

			AppSettingsService.Instance.Model.EnableNtfsMftIndex = true;

			NtfsIndexerStatusSnapshot status = await NtfsIndexClientService.Instance.RefreshStatusAsync();
			Assert.True(status.IsConnected);
			Assert.True(NtfsIndexClientService.Instance.IsConnectedAndActive);
			Assert.Equal(1, status.ReadyVolumeCount);
			Assert.True(NtfsIndexClientService.Instance.IsLocalVolumeReady(@"X:\Workspace"));

			// 1. 0ms 批量拉取文件夹大小直注入 FolderSizeService
			Assert.True(await NtfsIndexClientService.Instance.TryPopulateDirectoryAndChildSizesAsync(@"X:\Workspace"));
			Assert.True(FolderSizeService.Instance.TryGetCachedMetrics(@"X:\Workspace\Engine", out FolderSizeMetrics engineMetrics));
			Assert.Equal(81920L, engineMetrics.TotalBytes);
			Assert.Equal(1L, engineMetrics.FileCount);

			// 2. 毫秒级 MFT 命名管道秒搜
			NtfsInstantSearchResult instant = await NtfsIndexClientService.Instance.TryInstantSearchAsync(
				@"X:\Workspace",
				"*.slnx",
				new RecursiveSearchOptions(IncludeHidden: false, IncludeProtectedSystem: false, MaxResults: 100)
			);
			Assert.True(instant.Handled);
			Assert.Single(instant.Matches);
			Assert.Equal(@"X:\Workspace\Engine\InstantHit.slnx", instant.Matches[0].FullPath);

			// 3. 访问未在 MFT 索引中的真实本地沙盒目录（如非已索引盘符），验证 MainWindowViewModel 0 阻塞自动回退至常规 Win32 搜索！
			using MainWindowViewModel vm = MainWindowViewModel.CreateSingleTab(sandbox);
			await vm.NavigateActiveTabAsync(ExplorerLocation.FromLocalPath(sandbox), recordHistory: false, syncTree: false);
			await vm.StartRecursiveSearchInActiveTabAsync("FallbackTarget*");

			Assert.Single(vm.CurrentEntries);
			Assert.Equal("FallbackTarget.txt", vm.CurrentEntries[0].Name);
			Assert.Contains("搜索结果:", vm.FilterOrSearchBadgeText);

			// 4. 发送 ShutdownDaemon 指令优雅关闭守护管道
			Assert.True(await NtfsIndexClientService.Instance.StopDaemonAsync());
		} finally {
			serverCts.Cancel();
			NtfsIndexClientService.Instance.OverridePipeNameForTesting(null);
			AppSettingsService.Instance.Model.EnableNtfsMftIndex = origEnabled;
			AppSettingsService.Instance.SaveSettings();
			try {
				await Task.WhenAny(pipeServerLoop, Task.Delay(500));
			} catch {
			}
			try {
				if (Directory.Exists(sandbox)) {
					Directory.Delete(sandbox, recursive: true);
				}
			} catch {
			}
		}
	}

	[Fact]
	public async Task NtfsWindowsServiceHost_ReportsServiceFlagRejectsUnprivilegedShutdownAndStagesDevBuilds() {
		// 1. 开发构建目录与 UNC 路径必须触发暂存隔离，正式 Program Files 本地固定盘安装路径原地注册不暂存
		Assert.True(NtfsWindowsServiceManager.ShouldStageServiceBinary(@"D:\Source\repos\SimpleFileExplorer\bin\Debug\net10.0-windows10.0.19041.0\SimpleFileExplorer.exe"));
		Assert.True(NtfsWindowsServiceManager.ShouldStageServiceBinary(@"D:\Source\repos\SimpleFileExplorer\Source\SimpleFileExplorer\bin\Release\net10.0-windows10.0.19041.0\SimpleFileExplorer.exe"));
		Assert.True(NtfsWindowsServiceManager.ShouldStageServiceBinary(@"\\192.168.31.44\McpTestBench\Apps\SimpleFileExplorer\SimpleFileExplorer.exe"));
		Assert.False(NtfsWindowsServiceManager.ShouldStageServiceBinary(@"C:\Program Files\RainbowWolfer\SimpleFileExplorer\SimpleFileExplorer.exe"));

		// 2. 服务管道 SDDL 必须授予 SY/BA/AU 访问权并附带 Medium 完整性标签以允许普通用户直连
		string svcSddl = NtfsIndexerDaemonHost.BuildMachineWideServicePipeSddl();
		Assert.Contains("(A;;GA;;;SY)", svcSddl, StringComparison.Ordinal);
		Assert.Contains("(A;;GA;;;BA)", svcSddl, StringComparison.Ordinal);
		Assert.Contains("(A;;GA;;;AU)", svcSddl, StringComparison.Ordinal);
		Assert.Contains("S:(ML;;NW;;;ME)", svcSddl, StringComparison.Ordinal);

		// 3. 非管理员权限下查询本机 Windows 服务信息应零异常、零 UAC 返回
		NtfsWindowsServiceInfo queriedInfo = NtfsWindowsServiceManager.QueryServiceInfo();
		Assert.True(Enum.IsDefined(queriedInfo.State));

		// 4. 协议序列化向后兼容：含 IsWindowsService=true 与缺失末尾布尔字段的旧帧均可正确反序列化
		NtfsIndexerStatusSnapshot svcSnap = new() {
			IsConnected = true,
			IsWindowsService = true,
			DaemonPid = 4321,
			MemoryWorkingSetBytes = 64 * 1024 * 1024,
			MutationVersion = 9,
			Volumes = [],
		};
		using (MemoryStream ms = new()) {
			using (BinaryWriter bw = new(ms, Encoding.UTF8, leaveOpen: true)) {
				NtfsIndexIpcProtocol.WriteStatusSnapshot(bw, svcSnap);
			}
			ms.Position = 0;
			using (BinaryReader br = new(ms, Encoding.UTF8, leaveOpen: true)) {
				NtfsIndexerStatusSnapshot decoded = NtfsIndexIpcProtocol.ReadStatusSnapshot(br);
				Assert.True(decoded.IsConnected);
				Assert.True(decoded.IsWindowsService);
				Assert.Equal(4321, decoded.DaemonPid);
			}
			// 截断最后 1 字节模拟旧版守护进程响应
			ms.SetLength(ms.Length - 1);
			ms.Position = 0;
			using (BinaryReader legacyReader = new(ms, Encoding.UTF8, leaveOpen: true)) {
				NtfsIndexerStatusSnapshot legacyDecoded = NtfsIndexIpcProtocol.ReadStatusSnapshot(legacyReader);
				Assert.True(legacyDecoded.IsConnected);
				Assert.False(legacyDecoded.IsWindowsService);
				Assert.Equal(4321, legacyDecoded.DaemonPid);
			}
		}

		// 5. 以 Windows Service 模式启动的协调器必须回传 IsWindowsService=true 并拒绝普通用户通过管道关闭服务
		string testPipeName = "SFE.M12.ServiceHostTest." + Guid.NewGuid().ToString("N");
		using CancellationTokenSource serverCts = new();
		using NtfsIndexEngineCoordinator coordinator = new(isWindowsServiceHost: true);
		bool shutdownEventFired = false;
		coordinator.ShutdownRequested += () => shutdownEventFired = true;
		string pipeSddl = NtfsIndexerDaemonHost.BuildCrossIntegrityPipeSddl(NtfsIndexIpcProtocol.GetCurrentUserSidString());

		Task pipeServerLoop = Task.Run(async () => {
			while (!serverCts.IsCancellationRequested) {
				using NamedPipeServerStream srv = NtfsIndexerDaemonHost.CreateCrossIntegrityServerPipe(testPipeName, pipeSddl);
				try {
					await srv.WaitForConnectionAsync(serverCts.Token);
					await coordinator.HandleClientStreamLoopAsync(srv, serverCts.Token);
				} catch (OperationCanceledException) {
					break;
				}
			}
		});

		try {
			NtfsIndexClientService.Instance.OverridePipeNameForTesting(testPipeName);
			NtfsIndexerStatusSnapshot snap = await NtfsIndexClientService.Instance.RefreshStatusAsync();
			Assert.True(snap.IsConnected);
			Assert.True(snap.IsWindowsService);

			// 断开客户端长连接，让单线程测试管道服务端接受下一条直连 RPC
			NtfsIndexClientService.Instance.OverridePipeNameForTesting(null);

			// 直接向管道发送 ShutdownDaemon 指令，Windows Service 宿主应拒绝（返回 false 且保持在线）
			using NamedPipeClientStream rawClient = new(".", testPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
			await rawClient.ConnectAsync(1000, serverCts.Token);
			byte[] req = [(byte)NtfsIndexOpCode.ShutdownDaemon];
			await NtfsIndexIpcProtocol.WriteFrameAsync(rawClient, req, req.Length, serverCts.Token);
			byte[]? resp = await NtfsIndexIpcProtocol.ReadFrameAsync(rawClient, serverCts.Token);
			Assert.NotNull(resp);
			Assert.Single(resp);
			Assert.Equal(0, resp[0]);
			Assert.False(shutdownEventFired);
		} finally {
			serverCts.Cancel();
			NtfsIndexClientService.Instance.OverridePipeNameForTesting(null);
			try {
				await Task.WhenAny(pipeServerLoop, Task.Delay(500));
			} catch {
			}
		}
	}

	private static int WriteFileNameAttribute(Span<byte> dest, int parentRecordIdx, byte nameSpace, string fileName) {
		int nameBytes = fileName.Length * 2;
		int payloadLen = 66 + nameBytes;
		int totalAttrLen = (24 + payloadLen + 7) & ~7;

		BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(0, 4), 0x30U); // $FILE_NAME
		BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(4, 4), (uint)totalAttrLen);
		dest[8] = 0; // Resident
		BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(16, 4), (uint)payloadLen);
		BinaryPrimitives.WriteUInt16LittleEndian(dest.Slice(20, 2), 24);

		Span<byte> payload = dest.Slice(24, payloadLen);
		BinaryPrimitives.WriteUInt64LittleEndian(payload.Slice(0, 8), (ulong)(uint)parentRecordIdx | (1UL << 48));
		payload[64] = (byte)fileName.Length;
		payload[65] = nameSpace;
		_ = Encoding.Unicode.GetBytes(fileName, payload.Slice(66, nameBytes));
		return totalAttrLen;
	}

	private static ParsedMftRecord CreateSyntheticDirRecord(int recIdx, int parentIdx, string name) {
		ParsedMftRecord rec = new() {
			RecordIndex = recIdx,
			BaseRecordIndex = recIdx,
			IsInUse = true,
			IsDirectory = true,
			HasStandardInfo = true,
			FileAttributes = (uint)FileAttributes.Directory,
		};
		if (!string.IsNullOrEmpty(name)) {
			rec.NameLinks.Add(new ParsedFileNameLink(parentIdx, 1, name));
		}
		return rec;
	}

	private static ParsedMftRecord CreateSyntheticFileRecord(
		int recIdx,
		int parentIdx,
		string name,
		long sizeBytes,
		long modFt,
		FileAttributes extraAttrs = FileAttributes.Normal
	) {
		return new ParsedMftRecord {
			RecordIndex = recIdx,
			BaseRecordIndex = recIdx,
			IsInUse = true,
			IsDirectory = false,
			HasStandardInfo = true,
			FileAttributes = (uint)extraAttrs,
			ModificationFileTime = modFt,
			CreationFileTime = modFt,
			HasPrimaryDataStreamSize = true,
			PrimaryDataSizeBytes = sizeBytes,
			NameLinks = { new ParsedFileNameLink(parentIdx, 1, name) },
		};
	}
}
