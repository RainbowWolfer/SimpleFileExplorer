#if DEBUG
using MAX.MCP.WpfProbe;
using System;
using System.Diagnostics;
using WpfVisualTreeMcp.Inspector;

namespace SimpleFileExplorer;

public partial class App {
	private ProbeHost? mcpWpfProbe;

	private void StartMcpProbes() {
		try {
			mcpWpfProbe = ProbeHost.Start();
		} catch (Exception ex) {
			Debug.WriteLine($"Failed to start WpfBuddy MCP probe: {ex}");
		}

		try {
			InspectorService.Initialize(Environment.ProcessId);
		} catch (Exception ex) {
			Debug.WriteLine($"Failed to start WPF visual tree inspector: {ex}");
		}
	}

	private void StopMcpProbes() {
		try {
			mcpWpfProbe?.Dispose();
			mcpWpfProbe = null;
		} catch (Exception ex) {
			Debug.WriteLine($"Failed to stop WpfBuddy MCP probe: {ex}");
		}

		try {
			InspectorService.Instance?.Dispose();
		} catch (Exception ex) {
			Debug.WriteLine($"Failed to stop WPF visual tree inspector: {ex}");
		}
	}
}
#endif