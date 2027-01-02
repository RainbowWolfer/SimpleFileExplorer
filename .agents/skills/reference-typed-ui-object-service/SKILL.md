---
name: reference-typed-ui-object-service
description: ViewHost 挂载与 IUIObjectService<T> 宿主视图服务完整 API 参考。当用户在 ViewModel 中需要获取宿主 Window / UserControl、响应 Loaded / LoadedOnce 生命周期、或了解当前无 DevExpress 架构下的视图服务机制时自动加载。
---

# ViewHost 与 `IUIObjectService<T>` 参考

本项目已移除 `DevExpressMvvm`、`ServiceBase` 与 `<dxmvvm:Interaction.Behaviors>`，改用轻量附加属性 `ViewHost.Attach` 与纯 C# 包装器 `UIObjectService<T>`。

## 1. XAML 挂载方式

- **普通 `UserControl` / 弹窗**：使用 `Style="{StaticResource UserControlStyle}"` 或 `Style="{StaticResource DialogStyle.Base}"`，样式已内置 `<Setter Property="vms:ViewHost.Attach" Value="True"/>`，无需额外配置。
- **主窗口（`WindowBase`）**：直接在根标签设置 `f:ViewHost.Attach="True"`。

## 2. ViewModel 中获取宿主元素与服务

| 基类 | 宿主视图获取方法 | 说明 |
| :--- | :--- | :--- |
| `WindowViewModelBase` | `GetWindowService()` → `IUIObjectService<Window>?` | 未挂载或单测无窗口时安全返回 `null` |
| `UserControlViewModelBase` | `GetUserControlService()` → `IUIObjectService<UserControl>?` | 未挂载时安全返回 `null` |
| `DialogViewModel<T>` | `GetDialogUserControlService()` → `IUIObjectService<UserControl>?` | 弹窗由 `DialogHost` 自动挂载 |

- **生命周期回调**：`ViewHost` 在控件 `Loaded` 时自动调用 `LoadedCommand`（每次加载）与 `LoadedOnceCommand`（每个元素实例仅首次触发）。
- **弹窗调用**：统一使用强类型 `DialogHost.ShowOKCancel<XxxDialog>(this, param)` / `DialogHost.ShowDialog<XxxDialog>(this, param)`，自动解析当前 ViewModel 的宿主窗口作为 `Owner`。
- **消息框与调度器**：`MessageBoxService` 与 `DispatcherService` 均为纯 C# 实现，后台线程访问不会触发 `VerifyAccess()` 异常。
