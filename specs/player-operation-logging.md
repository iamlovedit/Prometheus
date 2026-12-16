# 玩家操作与诊断日志

`Operation` 记录业务操作及结果，`Diagnostic` 记录 HTTP、WebSocket、缓存和异常等技术信息。技术诊断同时遵守[后端约定](./backend-conventions.md)，安全和隐私要求取更严格者。

## 1. 日志开关

**以下所有写入要求仅在日志启用时生效。** 设置页提供“启用日志”开关和说明，首次安装或未配置时默认关闭。选择跨重启保留，切换立即生效。

| 状态 | 采集与存储 | 界面 |
| --- | --- | --- |
| 开启 | 内存和文件 Sink 开始接收事件 | 显示“查看日志与诊断”入口，面板可用 |
| 关闭 | 所有来源和级别（含 WebSocket、异常、`Fatal`）均不进入任何 Sink，不创建新日志文件 | 隐藏入口，已打开的面板显示“未启用”，禁用查询、筛选、暂停和清空 |

关闭时先停止采集，再清空当前会话的内存日志。此次自动清空不产生日志，已有文件仍按 [7 天保留策略](#清空与保留)清理。

## 2. 来源与记录归属

只在能够确认业务结果的地方记录一次。手动和自动执行同一业务动作时共用事件名，用 `Origin` 区分。

| `Origin` | 触发与记录位置 |
| --- | --- |
| `Manual` | 玩家从 Prometheus 发起。入口创建 `OperationId` 并提供 `Module` 和 UI 上下文。ViewModel 直接等待服务调用时可统一记录开始与结果，下层不得重复记录 |
| `Automation` | 自动化编排者记录。`MatchService` 负责自动接受和重连，复用对应手动事件名，不另写 `automation.*.execute` 结果 |
| `Observed` | 仅从 LCU 事件或快照观察到的变化。无应用操作上下文时不得推断玩家通过 Prometheus 发起操作 |
| `System` | 应用生命周期、自动连接及恢复逻辑 |

`HttpServiceBase` 和 `HttpService` 仅记录诊断，不从 URL 推断玩家操作。`LeagueClient` 只按 [WebSocket 规则](#83-lcu-websocket-订阅事件诊断日志)记录接收事件，不替业务层判定结果。

## 3. 操作结果与级别

`Outcome` 与日志级别分别记录。下表是默认映射。

| `Outcome` | 判定 | 默认级别 |
| --- | --- | --- |
| `Started` | 进入执行，可用于耗时、可能中断或需关联重试的操作 | `Debug` |
| `Succeeded` | 满足预先定义的[成功条件](#6-成功判定与重试) | `Information` |
| `Cancelled` | 玩家取消、阶段切换或应用生命周期取消 | `Information` |
| `Rejected` | 前置条件不满足、LCU 状态不允许或服务明确拒绝 | `Warning` |
| `Skipped` | 幂等保护、重复触发或当前无需执行 | `Warning` |
| `Failed` | 最终失败且不再自动重试 | `Error` |

部分成功用 `Warning`。`Fatal` 仅用于应用无法继续运行的情形。取消文件选择、拦截重复点击等正常路径不记异常栈。

## 4. 事件范围与优先级

### 4.1 P0 必须记录

每个 P0 操作必须有一条最终结果，`Started` 和单次重试不能替代它。默认配置可能不采集 `Debug`，最终结果不得只用 `Debug`。尚未接入 UI 的服务动作在接入时同样遵守。

| 领域 | 事件名 | 操作 | 安全上下文字段 |
| --- | --- | --- | --- |
| 匹配 | `match.ready_check.accept` | 手动或自动接受就绪检查 | `GameflowPhase`、`PhaseInstance` |
| 对局 | `match.reconnect` | 手动或自动重连游戏 | `GameflowPhase`、`AttemptCount` |
| 自动化 | `automation.auto_accept.changed` | 开启或关闭自动接受 | `OldValue`、`NewValue`、`Module` |
| 自动化 | `automation.auto_reconnect.changed` | 开启或关闭自动重连 | `OldValue`、`NewValue`、`Module` |
| 自动化 | `automation.aram_bench_swap.changed` | 开启或关闭大乱斗自动换英雄 | `OldValue`、`NewValue`、`Module` |
| 自动化 | `automation.aram_bench_preferences.changed` | 修改大乱斗目标英雄优先级 | `OldCount`、`NewCount`、`Module` |
| 自动化 | `automation.auto_pick.changed` · `automation.auto_ban.changed` | 开启或关闭自动选用 / 禁用英雄 | `OldValue`、`NewValue`、`Module` |
| 自动化 | `automation.auto_pick_preferences.changed` · `automation.auto_ban_preferences.changed` | 修改自动选用 / 禁用候选优先级 | `OldCount`、`NewCount`、`Module` |
| BP | `champ_select.pick` | 选择或锁定英雄 | `ActionId`、`ChampionId` |
| BP | `champ_select.ban` | 禁用英雄 | `ActionId`、`ChampionId` |
| BP | `champ_select.bench.swap` | 手动或自动从大乱斗替补席交换英雄 | `ChampionId`、`PhaseInstance`、`AttemptCount` |
| 符文 | `rune.page.create` | 创建符文页 | 安全的页面标识，不得记录完整请求体 |
| 符文 | `rune.page.delete` | 删除符文页 | `RunePageId` |
| 符文 | `rune.page.apply` | 应用符文页 | `RunePageId` |
| 玩家资料 | `profile.background.changed` | 修改生涯背景 | `SkinId` |
| 玩家资料 | `profile.icon.changed` | 修改召唤师头像 | `ProfileIconId` |
| 社交状态 | `social.availability.changed` | 修改在线状态 | 枚举化的新状态 |
| 社交状态 | `social.status_message.changed` | 修改个性签名 | `IsEmpty`、`TextLength` |
| 社交状态 | `social.rank_display.changed` | 修改展示段位 | `QueueType`、`Tier`、`Division` |
| 房间 | `lobby.practice.create` | 创建训练模式房间 | `HasPassword`、安全的房间配置 |
| 房间 | `lobby.matchmade.create` | 创建匹配队列房间 | `QueueId`、`GameflowPhase`、`ConnectionState` |
| 房间 | `lobby.matchmade.change` | 在已有匹配房间内切换队列 | `QueueId`、`GameflowPhase`、`ConnectionState` |
| 诊断 | `diagnostics.logs.clear` | 清空日志面板的内存记录 | `PreviousCount`、清理范围 |

[伴随窗口一键应用符文](./lcu-champion-select-companion.md#一键应用)属于一次手动操作。新建托管页时 `rune.page.create` 与 `rune.page.apply` 共享 `OperationId`，各自记录结果。只有写入并回读确认后才记应用成功。可附 `RunePageId`、`ChampionId`、`QueueId` 和安全错误码。

### 4.2 P1 建议记录

- 客户端显示、闪烁、最小化、退出等控制操作，成功用 `Information`，失败用 `Error`。
- 手动重试连接、刷新对局，导出皮肤或头像。
- 语言或主题等持久化设置仅在值确实变化时记录 `OldValue` 和 `NewValue`。
- 搜索无结果、战绩或详情加载失败。仅记录下文允许的安全字段。
- 应用启动、正常退出请求，来源为 `System`。

### 4.3 P2 默认不记录

仅在明确排障时用 `Debug` 记录页面导航与返回、筛选、分页、选中、展开、悬停、滚动、文本变更及复制动作。只读加载成功、轮询、缓存命中和未变化快照不记为操作日志。

日志面板的搜索、级别过滤、暂停和自动滚动属于 P2。手动[清空日志](#清空与保留)属于 P0。

## 5. 结构化事件模型

以下字段是每条操作日志的必填项。时间戳和级别由 Serilog 提供。

| 字段 | 约定 |
| --- | --- |
| `Kind`、`Category` | `Kind=Operation`，按 `Match`、`Automation` 等业务域分类 |
| `EventName` | 小写点分业务名，按 `<domain>.<resource>.<action>` 命名，如 `match.ready_check.accept`。不用控件名、本地化文本或结果后缀 |
| `Origin`、`Outcome` | 取前述来源与结果枚举 |
| `EventId` | 每次写入生成唯一 ID |
| `OperationId` | 同一操作的开始、重试和结果共用 |
| `AppSessionId` | 同一次应用运行共用，重启后更换 |
| `Module` | 入口模块或无 UI 时的服务域 |
| `DisplayMessage` | 玩家可读消息，仅供显示 |

三个 ID 使用 GUID 或等价随机标识。扩展字段必须在白名单内，按需选用事件表中的字段和以下上下文。

- `ClientSessionId` 每次 LCU 连接随机生成，不得从令牌派生。`TargetType`、`TargetId` 只标识英雄、皮肤、符文页等安全目标。
- `GameflowPhase`、`ConnectionState`、`PhaseInstance` 记录阶段、连接状态和阶段实例。`DurationMs` 记录从接受操作到最终结果的耗时，`AttemptCount` 记录执行次数。
- 错误只使用安全的 `ErrorType`、稳定 `ErrorCode`、`HttpStatusCode` 和经审查的摘要。

## 6. 成功判定与重试

`Succeeded` 必须有业务证据。仅 `await` 未抛异常、未发送请求、未初始化返回 `default` 或空值，均不能证明成功。

| 操作语义 | 成功条件 |
| --- | --- |
| LCU 接受请求 | 写入前检查连接和 `IHttpService.IsInitialized`，未满足记 `Rejected`。取得明确 2xx 后只能提示“请求已发送”或“已接受” |
| LCU 状态改变 | 除上述前置条件和 2xx 外，还须由 WebSocket、快照或后续查询确认目标状态。房间与符文分别按[队列确认](./quick-match-lobbies.md#创建与切换)和[符文回读](./lcu-champion-select-companion.md#一键应用)验收 |
| 持久化设置 | 新值生效且保存成功。仅实际变化时记录，可只写一条含安全新旧值或数量的结果 |
| 文件导出、清空日志 | 文件写入完成，或目标缓冲区达到预期状态 |

- 同一操作的每次尝试沿用 `OperationId`，单次重试仅记 `Debug`，最终只写一条含 `AttemptCount` 的摘要。自动接受和重连按 `PhaseInstance` 去重，同一阶段不重复记成功。
- 短时间内重复的网络错误聚合为含次数的摘要。此规则不合并合法 WebSocket 接收帧。

## 7. 全局异常

使用 `Kind=Diagnostic`、`Category=Diagnostics`、`Origin=System` 和稳定的点分 `EventName`。至少保留 `ErrorType`、异常边界、是否终止和不含源文件路径的安全调用栈。

| 异常边界 | 级别与后续处理 |
| --- | --- |
| WPF `DispatcherUnhandledException` | 可恢复用 `Warning`，未恢复用 `Fatal` |
| `TaskScheduler.UnobservedTaskException` | `Error`，记录后标记为已观察 |
| `AppDomain.CurrentDomain.UnhandledException` | `Fatal`，记录进程是否即将终止 |

致命异常退出前必须关闭并刷新 Serilog，确保已接受的事件落盘。

## 8. 隐私与脱敏

### 8.1 禁止记录

在调用 Serilog **之前**完成字段筛选与脱敏，不能依靠 Sink、正则或查看器事后清洗。以下内容不得进入任何日志，包括调试、异常及回退路径。

- LCU 令牌、Authorization 头、完整客户端命令行、含令牌的连接指纹及其直接派生标识、房间密码。
- 完整 HTTP 请求体或响应体、WebSocket 原始帧及未脱敏的 `Data`。操作事件不得附加任意请求对象、响应对象或动态 JSON。
- 签名、聊天或剪贴板正文，原始搜索词，完整昵称、Riot ID、PUUID、SummonerId 等身份数据，完整本地路径。
- 未审查的异常消息或 URL。不得通过这些字段间接泄漏上述内容。

### 8.2 安全替代字段

| 数据 | 可记录的属性 |
| --- | --- |
| 搜索词 | `QueryLength`、是否找到、结果数量、耗时。确需关联时使用会话级加盐哈希 |
| 玩家身份 | 会话内随机别名或会话级加盐哈希 |
| 个性签名、房间密码 | 签名仅记 `IsEmpty`、`TextLength` 或 `OldLength`、`NewLength`，密码仅记 `HasPassword` |
| 导出文件 | `AssetType`、`AssetId`、扩展名和操作结果 |

### 8.3 LCU WebSocket 订阅事件诊断日志

日志启用时，`LeagueClient` 对每个通过 [WAMP 帧校验](./backend-conventions.md#5-websocket-事件)的 `OnJsonApiEvent`，在全局观察者和 URI 回调之前写且只写一条 `Information` 诊断日志。没有订阅者或内容重复也照常记录。订阅者、ViewModel 和 `MatchService` 不重复记录接收事件，可单独记录业务结果。

| 属性 | 要求 |
| --- | --- |
| `Kind`、`EventName` | `Diagnostic`、`lcu.websocket.event.received` |
| `Category`、`Origin` | `WebSocket`、`Observed` |
| `EventType`、`Uri` | 经过安全字符串检查的类型和脱敏 URI |
| `Data` | 递归脱敏的紧凑 JSON，保留全部非敏感数据 |
| `DataRedactedFieldCount` | 替换或移除的敏感字段或值数量 |
| `DataSanitizationFailed` | 脱敏是否失败 |
| `DataSanitizationErrorType` | 仅失败时记录安全异常类型，不记录异常消息 |

仅此诊断事件可附带脱敏后的 `Data`，不得将此例外用于 HTTP 或业务操作对象。统一脱敏器按以下规则处理。

1. 将 `Data` 复制为独立 JSON 树，遍历对象、数组和标量。字符串内嵌的 JSON 对象或数组也须递归处理后写回。保留字段名和结构，不修改分发原对象。
2. 凭据（含 token、Authorization、密码、secret、cookie）、身份（含 AccountId）、聊天、签名、剪贴板、搜索词及本地完整路径等敏感字段的值替换为 `[REDACTED]`。
3. 检查值本身。未知字段、嵌套字符串或 URI 含当前 LCU 令牌及其认证形式时，整值替换为 `[REDACTED]`。绝对本地路径、Basic/Bearer 凭据和完整命令行等标量也须整值替换。
4. URI 移除查询串和片段。`puuid`、`summoner(s)`、`account(s)`、`player(s)`、`user(s)`、`conversation(s)` 等身份段后的动态标识及长不透明标识段替换为 `[REDACTED]`。
5. 失败时写 `Data="[UNAVAILABLE]"`、`DataSanitizationFailed=true` 和安全异常类型。继续正常分发，禁止回退到原文或将未脱敏中间值传给 Serilog。

## 9. 日志面板与持久化

### 筛选与显示

- 面板区分 `Operation` 和 `Diagnostic`，支持按 `Category`、`Origin`、`Outcome`、级别、当前会话或时间范围、`EventName` 和安全属性筛选。操作视图默认只列最终结果，详细或调试视图可见开始与单次重试。
- 内存模型和 Sink 保留结构化属性。操作日志落盘须能恢复所有必填字段，可用 JSON 或输出属性的文本。禁止只存 `RenderMessage()` 或依靠消息解析筛选。
- 事件名、枚举、筛选和关联不随语言变化。显示文案可本地化，`en-US.xaml` 与 `zh-CN.xaml` 保持同步。

### 清空与保留

- 界面明确清理范围。默认“清空日志”只清空内存面板，保留磁盘文件。`diagnostics.logs.clear` 带 `PreviousCount`、清理范围和跳过内存 Sink 的标记，仅写持久化日志，面板保持为空。关闭日志时按[开关规则](#1-日志开关)静默清空。
- 若提供主动删除磁盘日志的功能，须独立确认，并在新的活动文件或独立审计 Sink 记录操作。自动过期清理无需确认。
- 操作和诊断可共用 Serilog 文件管道。按天滚动，运行中由文件 Sink 同时限制保留时间与文件数，最多保留 7 天。
- 每次启动即使日志关闭，也清理日志目录中最后写入时间超过 7 天的 `prometheus-*.jsonl`。保留其他文件，单文件失败不阻塞启动或后续清理。
- 如需不可抵赖审计，使用独立结构化 JSON 日志和独立保留策略。可清空的内存缓冲及普通文本文件不具备防篡改能力。

## 10. 验收标准与测试

以下场景都须测试，同时检查内存快照和落盘内容。

- [ ] 首次默认关闭，选择跨重启保留。关闭时所有 Sink 收到零条事件，不建新文件。开启立即采集，再关闭立即停止，仅清空内存。设置页和日志页同步响应。
- [ ] 每个 P0 事件都有明确成功断言和唯一最终结果。未初始化返回 `default` 不算成功。验证四种来源和成功、失败、取消、拒绝、跳过的映射，跨层无重复记录。
- [ ] `EventId` 逐条唯一，`OperationId` 贯穿开始、重试与最终摘要，`AppSessionId` 同次运行一致、跨运行不同。多次重试只产生一条带次数的摘要，相同设置值不重复记录。
- [ ] 两种 Sink 保留操作必填字段，面板可按类型、类别、来源、结果等属性筛选。切换语言后筛选不变，中英文资源键一致。
- [ ] 按禁记清单检查令牌、密码、命令行、完整请求与响应、签名、搜索词、玩家标识、文件路径和原始异常消息均未泄漏。
- [ ] 合法帧无论有无订阅者都在分发前逐帧记录一次。安全嵌套字段和数组保留，敏感值、嵌套 JSON、URI 身份段和令牌已脱敏。脱敏失败只留占位和安全错误类型，原事件仍正常分发。
- [ ] 手动清空后面板为空，磁盘保留清理范围与数量。启动与运行期间验证 7 天保留边界，未过期和文件名不匹配的文件不删除。
- [ ] 三类全局异常均产生含稳定事件名、异常类型、边界、终止状态和安全调用栈的诊断事件。致命异常退出前已刷新日志。
