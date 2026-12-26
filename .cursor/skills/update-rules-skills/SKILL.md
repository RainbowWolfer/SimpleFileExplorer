---
name: update-rules-skills
description: >-
  更新项目 rules（AGENTS.md / .cursor/rules/）和 skills（.agents/skills/ / .cursor/skills/）的专用入口。
  当用户要求修改项目规则、更新项目 skill、添加新约束、根据错误反例强化规范或调整加载策略时使用。
---

# 更新项目 Rules & Skills

本 skill 是修改本项目 AI 行为约束与项目级技能的统一入口，兼顾 **Gemini / Antigravity（`AGENTS.md` + `.agents/skills/`）** 与 **Cursor（`.cursor/rules/` + `.cursor/skills/`）**。

## 写法八条

1. **写在本职里**：硬约束放 `AGENTS.md` / `.cursor/rules/`，API 参考放 `reference-*` skill，多步操作放操作 skill。
2. **规则只留给编码助手**：只描述本仓库怎么写代码，不塞其它产品的运行时提示词或客户文档。
3. **少硬编码**：一般性约束不写死某一次版本或单次对话特例；库成员以本地源码为准。
4. **模糊就问**：需求不清、改法分叉或涉及结构重构时，先对齐再动手。
5. **先写要怎么做**：正面规则为主，模型反复写错时再补简短反例；不罗列已删除成员清单。
6. **结构可以改**：规则过长时拆到 `references/` 或 `reference-*` skill，先说明再改。
7. **充分泛化**：示例只演示模式，不把样本值写成死数字。
8. **先对齐再改**：动手前说明要改哪几份文件、改什么；双工具相关规则需明确是否同步更新。

---

## Step 0 — 当前项目规则与技能清单

### Rules
- Gemini / Antigravity 入口：根目录 `AGENTS.md`（核心硬约束速查，控制精简、远离 24KB 上限）
- 细分规则：`.cursor/rules/`（`wpf-core.mdc`、`csharp-syntax.mdc`、`architecture.mdc`、`editor-conventions.mdc`、`rw-libraries-reference.mdc`、`project-phase.mdc`、`clean-architecture-no-legacy-baggage.mdc`、`nuget-iron-rule.mdc`、`wpf-xaml.mdc`、`handycontrol-usage.mdc`、`icon-usage.mdc`、`controls-reference.mdc`）

### 项目级 Skills（`.agents/skills/` 与 `.cursor/skills/` 各 12 个）

> 跨项目通用技能（`write-commit-message`、`write-staged-commit-message`、`maintain-inno-installer`、`sync-template-ai-config`、`wpf-mcp-setup`、`debug-wpf-performance`）与 RW 基础库参考（`reference-timer`、`reference-wpf-parent-walk`）归全局 `F:\Collection\Documents\AI-Config` 托管，不要回填到模板项目里。

| Skill | 触发策略 | 类型 |
|---|---|---|
| `add-view` / `add-dialog` / `add-service` / `add-module` | 自动 | 操作脚手架 |
| `convert-to-containerless` | 仅显式要求 | 操作：无容器化改造 |
| `prepare-delivery` | 仅显式要求 | 操作：客户交付检查与去加密 |
| `initialize-new-project` | 仅显式要求 | 操作：项目初始化 Plan 生成（含 `references/`） |
| `review-rules` | 仅显式要求 | 审查：代码合规检查 |
| `reference-typed-ui-object-service` / `reference-loading-status` / `reference-enum-display` | 自动 | 项目 Framework API 参考 |
| `update-rules-skills` | 自动 | 元技能（本 skill） |

---

## Step 1 — 决定去向与去重检查

1. **先全局搜索去重**：在 `AGENTS.md`、`.cursor/rules/`、`.agents/skills/`、`.cursor/skills/` 中搜索核心关键词；已存在则告知用户并询问是否强化，禁止重复定义。
2. **按性质分层**：
   - 通用 C# / WPF / XAML / HC 硬约束 → 更新 `AGENTS.md` 对应摘要 + `.cursor/rules/<对应>.mdc`
   - 长篇 API 手册 / 代码模板 → 更新或新建 `reference-*` skill（超长可选文档拆到 `references/`）
   - 跨项目通用工具或纯 RW 基础库参考 → 应放全局 `F:\Collection\Documents\AI-Config`（改走 `manage-ai-config` skill），不要塞进项目模板
3. **Gemini Skill 规范**：`.agents/skills/<name>/SKILL.md` 使用 UTF-8 无 BOM + CRLF，frontmatter 仅含 `name` 和 `description`；需防误触的破坏性/专项技能在 `description` 开头显式写明「仅在用户明确点名或明确要求时加载」。

---

## Step 2 — 外科手术修改与校验

1. 只改用户要求的部分，保持原有编码与换行符不变。
2. 若改动涉及 C# 示例签名或引用，运行 `dotnet build -v quiet` 核验。
3. 若新增/删除了项目 Skill，同步更新本清单与 `.cursor/skills/update-rules-skills/SKILL.md`。
4. 完成后向用户简要汇报改了哪些文件、改动原因及双端同步情况。
