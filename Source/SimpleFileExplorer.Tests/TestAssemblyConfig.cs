using Xunit;

// 本项目采用无容器静态单例服务架构（AppSettingsService / FileOperationService / FolderSizeService / NtfsIndexClientService），
// 禁用测试类之间的并发竞争，确保 Undo 栈、配置模型与命名管道覆盖在确定性顺序下零抖动运行。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
