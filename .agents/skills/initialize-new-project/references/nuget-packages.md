# 常用 NuGet 包映射表

> **版本约束**：不要硬编码过时版本号；安装或写入 Plan 时，以团队内部源与 NuGet 当前稳定版本为准（遵守 `nuget-iron-rule`，禁止改源或自行 pack/push）。

| 用户选择 | NuGet 包名 | 适用项目 | 说明 |
|---|---|---|---|
| **DevExpress WPF（完整版）** | `DevExpress.Wpf.Core` | 主项目 | 核心 MVVM 框架（含 DevExpress.Mvvm，启用后移除 Framework 中的独立 `DevExpressMvvm` 包） |
| | `DevExpress.Wpf.Themes.Win11Light`（或其它主题包） | 主项目 | 主题包 |
| | `DevExpress.Wpf.Grid` / `LayoutControl` / `Docking` / `Ribbon` | 主项目 | 按原型按需引用 |
| **HandyControls** | `HandyControls` | 主项目 | 内部 fork；**禁止**引用官方 `HandyControl`；程序集/命名空间仍为 `HandyControl` |
| MaterialDesignInXaml | `MaterialDesignThemes` | 主项目 | Material Design 风格 |
| Panuon.UI.Silver | `Panuon.UI.Silver` | 主项目 | 现代化 UI 库 |
| 图标库（默认已有） | `RW.Icons` | 主项目 / Framework | 模板已内置，常规项目无需再装其它图标包 |
| FontAwesome（额外） | `FontAwesome.WPF` | 主项目 | 仅在用户明确要求补充时添加 |
| **默认图表库** | `RW.Common.Plot5` | Framework | ScottPlot5 封装（模板已包含，搭配 `PlotControlEx`） |
| LiveCharts / OxyPlot | `LiveCharts.Wpf` / `OxyPlot.Wpf` | 主项目 | 替代图表库 |
| **默认数据库** | `FreeSql` / `FreeSql.Extensions.JsonMap` / `FreeSql.Provider.Sqlite` / `FreeSql.Repository` | Framework | 模板已包含，Code First + Repository 模式 |
| SQL Server / PostgreSQL / MySQL | `Microsoft.Data.SqlClient` / `Npgsql` / `MySql.Data` | Framework | 对应数据库驱动 |
| Redis | `StackExchange.Redis` | Framework | 分布式缓存 |
| EF Core / Dapper | `Microsoft.EntityFrameworkCore.*` / `Dapper` | Framework | 替代 ORM |
| RestSharp | `RestSharp` | Framework | HTTP 客户端 |
| AutoMapper | `AutoMapper` | Framework | 替代对象映射（模板默认已用 Mapster） |
| Quartz.NET | `Quartz` | Framework | 任务调度 |
| FluentValidation | `FluentValidation` | Framework | 数据校验 |
