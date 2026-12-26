# HandyControls（内部 Fork）配置要点

仅当用户选择 HandyControls 时，将以下要点写入初始化 Plan。

> **强制遵守**：必须引用内部包 `HandyControls`，**禁止**引用官方包 `HandyControl`。程序集名与命名空间仍为 `HandyControl`，因此 pack URI 与 `using` 与官方一致。本地源码：`{LIBS_ROOT}HandyControls\`（路径变量见 `max-libraries-reference.mdc`）。

1. **主项目添加 NuGet 包**（`Source/SimpleFileExplorer/SimpleFileExplorer.csproj`）：
   ```xml
   <PackageReference Include="HandyControls" />
   ```

2. **在 `App.xaml` 合并资源字典**：
   ```xml
   <Application.Resources>
       <ResourceDictionary>
           <ResourceDictionary.MergedDictionaries>
               <ResourceDictionary Source="pack://application:,,,/HandyControl;component/Themes/SkinDefault.xaml"/>
               <ResourceDictionary Source="pack://application:,,,/HandyControl;component/Themes/Theme.xaml"/>
           </ResourceDictionary.MergedDictionaries>
       </ResourceDictionary>
   </Application.Resources>
   ```
   - 皮肤可选 `SkinDefault.xaml` / `SkinViolet.xaml` / `SkinDark.xaml`。

3. **XAML 命名空间与输入限长**：
   - 声明 `xmlns:hc="https://handyorg.github.io/handycontrol"`。
   - `<hc:TextBox>` / `<hc:PasswordBox>` 必须显式设置 `MaxLength="{x:Static shared:InputLimits.Text}"`（路径片段用 `Path`）；自由文本不要用可编辑 `ComboBox`。

4. **消息框集成**（改写 `Source/SimpleFileExplorer.Framework/ViewModelServices/MessageBoxServiceEx.cs`）：
   - 将内部系统 `MessageBox` 替换为 `HandyControl.Controls.MessageBox`（禁止使用 `var`，保持显式 `MessageBoxResult` 类型）。

5. **Plan 中必须包含的 Rules 与 UI 样式硬约束**：
   - 核对并保留 `.cursor/rules/handycontrol-usage.mdc`（若缺失则重建），必须覆盖：
     - 按原型图改样式时必须 `BasedOn` HC，**禁止**丢弃 HC 自创裸 WPF 皮肤
     - 继承/修改的 Style/Template 的 `x:Key` 必须为原 HC 键 + `.Custom`（如 `ButtonDefault.Custom`）
     - 复杂控件（DataGrid / ListBox / TreeView）大改模板前，先从 `{LIBS_ROOT}HandyControls\src\Shared\HandyControl_Shared\Themes\Styles\`（含 `Base\`）复制原始 Style/Template 再改
     - 选中 + 失焦**禁止**变灰，改为淡主题色（如 `LightPrimaryBrush`）
   - 每个页面/控件样式任务块必须写明：BasedOn 哪个 HC 键、覆盖哪些视觉差异、验收选中失焦色。
   - 更新 `.cursor/rules/architecture.mdc` 的「核心技术组件」章节，并确认 `max-libraries-reference.mdc` 已包含 `HandyControls` 路径。
