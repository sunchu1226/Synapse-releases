# Synapse Windows

Synapse Windows 是 [Houshenglab 的 Synapse](https://github.com/Houshenglab/Synapse-releases) 的社区 Windows 移植版。基于 MIT 授权的 [v1.1.138-build146](https://github.com/Houshenglab/Synapse-releases/releases/tag/v1.1.138-build146) 公开源码中的协作流程，使用 WPF 实现 Windows 原生界面。

## 启动

在 Windows 10 22H2 x64 上，把 ZIP 完整解压到一个目录，再双击 `win-x64/Synapse.Windows.exe`。压缩包自带 .NET 运行时。

1. 点「打开项目目录」选择本地文件夹，随后可在侧栏新建、重命名和归档会话。
2. 在「成员设置」确认所需连接。Codex 可使用本机安装的 `codex.exe` 及其 ChatGPT 登录。DeepSeek 需要 API 密钥，可在设置中保存，或用当前进程环境里的 `DEEPSEEK_API_KEY`。Antigravity 使用 [Google 官方 CLI](https://antigravity.google/docs/cli-getting-started/)，在独立终端首次运行 `agy` 并登录后即可接入。两种 CLI 可手工指定 EXE 路径。选择成员后可点「测试连接」，发送一条固定的短消息来检查回复。
3. 在「主聊」选择成员并发送任务。在「辅助讨论」勾选「参考主聊」可让另一位成员复核。也可以在主聊选中消息，点击「交给辅助讨论」把该条消息加入复核草稿。在「项目群聊」用 `@Codex`、`@DeepSeek` 或 `@Antigravity` 同时向多位成员发问。
4. 在「项目小队」输入共同目标。留空分工可由规划成员生成步骤，也可手工指定负责人、任务和上游步骤编号。小队会把对应上游交付传给后续步骤，最后汇总。失败或停止后，可在「任务记录」继续未交付步骤。自动选模使用成员设置中的候选 ID。
5. 用「添加文本附件」传入材料。在「技能库」导入并勾选本机 `SKILL.md`，把同一份要求传给参与的成员。

## 导入 Codex 项目历史

选择项目后，左侧「Codex 历史」自动查找当前账户在该目录下的本机 Codex 会话。打开面板可按标题查找、查看归档、分页预览。若项目曾移动，通过「历史目录」关联原工作路径，旧目录本身无需存在。

选中一条旧会话后，可以勾选多条文字消息并导入为新会话，也可以在右侧原文中选中一段文字后单独导入。新会话保留原会话和消息来源，旧 Codex 会话以及当前 Synapse 会话不变。随后可以在新会话继续发问，模型按已有的近期上下文上限读取已导入的文本。浏览和导入本身无需调用模型。

该入口读取本机 Codex 文字消息，不迁移工具日志、图片或工作目录文件。工作成果仍从实际项目目录、worktree 或原运行环境读取。

## 聊天时选模型

在输入框下方先选成员，再选模型。主聊和辅助讨论各自记住所选成员和模型。群聊为每位成员分别保留模型，仍按消息中的 @ 点名派发。点「刷新模型」可重查当前成员。读取失败时保留本次运行已读取的模型，并显示失败状态；初次读取失败时可用设置中的手工候选。

Antigravity 以已登录的 `agy models` 为可用列表。官方方案页上公布、当前 CLI 未开放的模型显示「已锁定」，供查看。CLI 实际返回的新版本和过渡模型仍按账户查询结果显示。辅助讨论的「参考主聊」会打开右侧参考区，显示近期主聊消息。

## 移植范围

| 原版工作流 | Windows 0.3.0 |
| --- | --- |
| 项目、主聊、辅助讨论、群聊 | 提供。群聊并行发给点名成员，后续轮次可参考已收到的群聊回答 |
| 会话列表、归档、分支 | 提供。分支复制当前标签选中消息及其之前的记录 |
| 小队规划、分工、依赖、汇总与续跑 | 提供。当前按分工顺序执行，续跑复用已保存的步骤交付 |
| 模型选择与 Orchestrator | 聊天内读取 Codex app-server、DeepSeek API 和 Antigravity CLI 模型。小队自动选模只使用可用候选 |
| 附件、Skill 与历史 | 提供本机文本附件和 SKILL.md。历史保存在项目会话中，由 Windows 版重发近期上下文 |
| 额度与余额 | Codex 时间窗和重置时间，DeepSeek API 余额。Antigravity 额度可在 CLI 运行 `/usage` 查看 |
| 更广的集成 | 原版的 CLI 原生历史同步、Antigravity ACP 审批、自定义成员、二进制附件、额度预测、浏览器组件、自更新和 macOS 外观功能待移植 |

Codex 默认采用只读沙箱。主聊和小队手动分工可为指定 Codex 请求启用项目写入。Antigravity 使用官方 CLI 的默认审批模式。附件正文和选中的技能会随请求发给参与的服务商。会话和小队任务保存在 `%LOCALAPPDATA%\SynapseWindows`，DeepSeek 密钥使用 Windows DPAPI 按用户加密。

## 构建和验证

使用 .NET 10 SDK，在 Windows PowerShell 中执行 `./scripts/build.ps1`。脚本生成 `dist/win-x64`、自包含 ZIP、SHA-256 和冒烟测试报告。用 `-DotNet <完整路径>` 可指定本地 SDK。

## 授权

保留 Houshenglab 的 [MIT 许可](LICENSE)与署名。此 Windows 构建由社区维护。Codex、DeepSeek 与 Antigravity 各自提供账户、服务和额度。
