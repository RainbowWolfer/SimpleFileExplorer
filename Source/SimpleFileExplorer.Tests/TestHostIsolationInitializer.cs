using SimpleFileExplorer.Framework.Configs;
using System;
using System.IO;
using System.Runtime.CompilerServices;

namespace SimpleFileExplorer.Tests;

internal static class TestHostIsolationInitializer {
	private static string? isolatedRoot;

	[ModuleInitializer]
	internal static void Initialize() {
		string root = Path.Combine(Path.GetTempPath(), $"SFE_TestAppData_{Environment.ProcessId}_{Guid.NewGuid():N}");
		isolatedRoot = root;
		FolderConfig.OverrideLocalAppFolderForTesting(root);
		AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
	}

	private static void OnProcessExit(object? sender, EventArgs e) {
		string? root = isolatedRoot;
		if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) {
			return;
		}
		try {
			Directory.Delete(root, recursive: true);
		} catch {
			// Best-effort cleanup of temp test directory on exit.
		}
	}
}
