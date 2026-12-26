---
name: add-dialog
description: >-
  在 SimpleFileExplorer 客户端中新建一个弹窗对话框，包含 Parameter record、DialogViewModel 和调用方的注册写法。
  当用户需要新建弹窗、编辑对话框、确认框时使用。
disable-model-invocation: false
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

## Step 2 — Dialog View（XAML）

先读取 `Source/XAML_Preset.txt` 中 `-------------- Dialog --------------` 区段复制 xmlns，注意：

- `Style="{StaticResource DialogStyle.Base}"`（`StaticResource`，不是 `DynamicResource`）
- `DataContext="{core:DISource Type=local:XxxDialogViewModel}"`

---

## Step 3 — 调用方 View（XAML）注册

```xml
<dxmvvm:Interaction.Behaviors>
    <f:DialogService Name="XxxDialog" ContentType="{x:Type dialogs:XxxDialog}"/>
</dxmvvm:Interaction.Behaviors>
```

`dialogs` 命名空间：

```xml
xmlns:dialogs="clr-namespace:SimpleFileExplorer.<模块名>.Views.Dialogs"
```

XAML 里的类型是 `DialogService`，不是 `DialogServiceEx`。

---

## Step 4 — 调用方 ViewModel 注册与调用

```csharp
using SimpleFileExplorer.Framework.ViewModelServices;

public IDialogServiceEx XxxDialog => GetService<IDialogServiceEx>(nameof(XxxDialog));

public IDelegateCommand AddCommand => field ??= new DelegateCommand(Add);
private void Add()
{
    XxxDialogParameter parameter = new(null);
    if (XxxDialog.ShowOKCancel(this, parameter))
    {
        XxxItem result = parameter.Result;
    }
}
```

`IDialogServiceEx` 是 ViewModel 服务，XAML `<dxmvvm:Interaction.Behaviors>` 注册，构造函数不要注入。

| 方法 | 作用 |
|---|---|
| `ShowOKCancel(parentVM, parameter)` | 模态；`true` 表示确定 |
| `ShowDialog(parentVM, parameter)` | 模态；返回 `DialogResult` |

---

## 检查清单

- [ ] Parameter 使用 `record`，构造参数为传入值，属性为传出值
- [ ] ViewModel 继承 `DialogViewModelOkCancel<T>`（或 Ok / 自定义 `DialogViewModel<T>`）
- [ ] 标题用 `DialogTitle`
- [ ] 传出结果在 `OnConfirmed()` 写入 `Parameter.Result`
- [ ] 校验写在 `Validate(out string message)`
- [ ] Dialog View 使用 `Style="{StaticResource DialogStyle.Base}"`
- [ ] 调用方 XAML 已声明 `f:DialogService`，`Name` 与 ViewModel 属性名一致
- [ ] 调用方用 `GetService<IDialogServiceEx>(nameof(XxxDialog))`
- [ ] 对话框内输入框已显式 `MaxLength="{x:Static shared:InputLimits.Path/Text}"`（完整路径用文件夹选择器）
