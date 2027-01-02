---
name: add-dialog
description: >-
  在 SimpleFileExplorer 客户端中新建一个弹窗对话框，包含 Parameter record、DialogViewModel 和调用方的注册写法。
  当用户需要新建弹窗、编辑对话框、确认框时使用。
---

# 新建弹窗对话框

## 文件组织

Dialog 的所有代码（UserControl、Parameter、ViewModel）写在**同一个 `.xaml.cs` 文件**中，放在 `Views/Dialogs/` 目录下。

对话框基类在 `SimpleFileExplorer.Framework.ViewModels`：

| 基类 | 何时用 |
|---|---|
| `DialogViewModel<T>` | 自定义按钮（重写 `GetDialogCommands`） |
| `DialogViewModelOk<T>` | 只有确定 |
| `DialogViewModelOkCancel<T>` | 确定 / 取消（编辑、新建） |

无参数时用非泛型：`DialogViewModel` / `DialogViewModelOk` / `DialogViewModelOkCancel`。

---

## Step 1 — Dialog 文件（`.xaml.cs`）

```csharp
namespace SimpleFileExplorer.<模块名>.Views.Dialogs;

public partial class XxxDialog : UserControl
{
    public XxxDialog() => InitializeComponent();
}

internal record XxxDialogParameter(XxxItem? Item)
{
    public XxxItem? Result { get; set; }
}

internal class XxxDialogViewModel : DialogViewModelOkCancel<XxxDialogParameter>
{
    public SomeModel EditTarget { get; } = new();

    protected override void OnInitialized()
    {
        // Parameter 和 ParentViewModel 均已就绪
        if (Parameter.Item is not null)
        {
            DialogTitle = "编辑";
        }
        else
        {
            DialogTitle = "新增";
        }
    }

    protected override bool Validate(out string message)
    {
        if (!EditTarget.IsValid(out message))
        {
            return false;
        }

        return true;
    }

    protected override bool OnConfirmed()
    {
        Parameter.Result = EditTarget;
        return true;
    }
}
```

确定时走 `Validate` → `OnConfirmed`。校验失败会挡住关闭并弹出错误。不要写不存在的 `Closing` / `DialogResultConfirm`。

---

## Step 2 — Dialog View（XAML & Code-Behind）

- XAML 顶层设置 `Style="{StaticResource DialogStyle.Base}"`（`StaticResource`，自动挂载 `f:ViewHost.Attach="True"`）
- Code-Behind 构造函数中显式赋值 `DataContext = new XxxDialogViewModel();`（无 Autofac 容器，禁止 `{core:DISource ...}`）

---

## Step 3 — 调用方 ViewModel 直接强类型调用

无需在调用方 XAML 注册任何 Behavior 或字符串名称，直接通过 `DialogHost` 泛型调用：

```csharp
using SimpleFileExplorer.Framework.Mvvm;
using SimpleFileExplorer.Framework.ViewModelServices;
using SimpleFileExplorer.Views.Dialogs;

public IDelegateCommand AddCommand => field ??= new DelegateCommand(Add);
private void Add() {
	XxxDialogParameter parameter = new(null);
	if (DialogHost.ShowOKCancel<XxxDialog>(this, parameter)) {
		XxxItem? result = parameter.Result;
	}
}
```

| 方法 | 作用 |
|---|---|
| `DialogHost.ShowOKCancel<TDialog>(parentVM, parameter, options?)` | 模态；`true` 表示确定 |
| `DialogHost.ShowDialog<TDialog>(parentVM, parameter, options?)` | 模态或非模态；返回 `DialogResult`（`options` 可配 `SingleInstance` / `SetOwner` / `ShowDialogWindow`） |

---

## 检查清单

- [ ] Parameter 使用 `record`，构造参数为传入值，属性为传出值
- [ ] ViewModel 继承 `DialogViewModelOkCancel<T>`（或 Ok / 自定义 `DialogViewModel<T>`）
- [ ] 标题用 `DialogTitle`
- [ ] 传出结果在 `OnConfirmed()` 写入 `Parameter.Result`
- [ ] 校验写在 `Validate(out string message)`
- [ ] Dialog View 使用 `Style="{StaticResource DialogStyle.Base}"` 并在构造函数显式赋值 `DataContext`
- [ ] 调用方直接使用 `DialogHost.ShowOKCancel<XxxDialog>(...)` / `DialogHost.ShowDialog<XxxDialog>(...)`
- [ ] 对话框内输入框已显式 `MaxLength="{x:Static shared:InputLimits.Path/Text}"`（完整路径用文件夹选择器）
