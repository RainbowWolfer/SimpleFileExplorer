namespace SimpleFileExplorer.Framework.FileSystem;

public enum DetailsColumnKind : byte {
	RowNumber = 0,
	Name = 1,
	Type = 2,
	Size = 3,
	ModifiedTime = 4,
	CreatedTime = 5,
	DriveFreeSpace = 6,
	DriveUsageBar = 7,
	ParentPath = 8,
	ImageDimensions = 9,
	MediaInfo = 10,
	FileVersion = 11,
	FileHash = 12,
	PluginInfo = 13,
	DriveUsedSpace = 14,
	DriveUsedPercent = 15,
	DriveFileSystem = 16,
	DriveVolumeSerial = 17,
	DriveClusterSize = 18,
}

public sealed record ColumnStateSnapshot(
	DetailsColumnKind Kind,
	double Width,
	bool IsVisible
);
