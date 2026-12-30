using SimpleFileExplorer.Framework.Utilities;
using SimpleFileExplorer.Services;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SimpleFileExplorer.Tests;

public sealed class SingleInstanceCoordinatorTests {
	[Fact]
	public async Task SingleInstanceCoordinator_ForwardsUnicodeAndSpacedArgsOverNamedPipe() {
		string uniqueKey = "SFE_Test_SingleInstance_" + Guid.NewGuid().ToString("N");
		Assert.True(SingleInstanceCoordinator.TryAcquirePrimary(
			mutexName: uniqueKey,
			pipeName: uniqueKey,
			args: [],
			out SingleInstanceCoordinator? primary,
			activateExistingWindow: false
		));
		Assert.NotNull(primary);

		using SingleInstanceCoordinator owner = primary!;
		TaskCompletionSource<IReadOnlyList<string>> receivedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		owner.StartPipeServer(args => _ = receivedTcs.TrySetResult(args));

		// 给命名管道服务端短暂就绪时间后模拟二次唤起
		await Task.Delay(50);

		string[] expectedArgs = [@"C:\Users\Test User\文档\My Folder (1)", "--select"];
		bool acquiredSecond = SingleInstanceCoordinator.TryAcquirePrimary(
			mutexName: uniqueKey,
			pipeName: uniqueKey,
			args: expectedArgs,
			out SingleInstanceCoordinator? second,
			activateExistingWindow: false
		);

		Assert.False(acquiredSecond);
		Assert.Null(second);

		using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(5));
		IReadOnlyList<string> received = await receivedTcs.Task.WaitAsync(timeoutCts.Token);
		Assert.Equal(expectedArgs, received);
	}

	[Fact]
	public void SingleInstanceCoordinator_ParseArgsPayload_SupportsJsonAndLegacyPipeFormat() {
		string jsonPayload = SingleInstanceCoordinator.SerializeArgsPayload([@"D:\A B\测试", "flag"]);
		Assert.Equal([@"D:\A B\测试", "flag"], SingleInstanceCoordinator.ParseArgsPayload(jsonPayload));

		Assert.Equal([@"C:\Windows", @"D:\Temp"], SingleInstanceCoordinator.ParseArgsPayload(@"C:\Windows|D:\Temp"));
		Assert.Empty(SingleInstanceCoordinator.ParseArgsPayload("   "));
	}

	[Fact]
	public void AppDiagnosticsSnapshot_CreatesAndSerializesWithSystemTextJson() {
		AppDiagnosticsSnapshot snapshot = AppDiagnosticsSnapshot.Create(stopWatchElapsedMilliseconds: 42);
		Assert.False(string.IsNullOrWhiteSpace(snapshot.AppName));
		Assert.Equal(42, snapshot.StopWatchElapsedMilliseconds);
		Assert.True(snapshot.ProcessId > 0);

		string json = JsonSerializer.Serialize(snapshot);
		Assert.Contains(snapshot.AppName, json);
		Assert.Contains("LoadedAssemblies", json);
	}
}
