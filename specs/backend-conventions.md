# 后端约定

适用于 `src/Services/` 和所有访问英雄联盟客户端（LCU）或外部数据源的模块。新增与改造均须遵守，存量代码在重构时按此收敛。

## 1. 服务边界

Prometheus 不依赖自建服务端。View 和 ViewModel 只通过 `Prometheus.Services.Interfaces` 访问数据，不直接发送 HTTP 或 WebSocket 请求。实现在 `Prometheus.Services`。

| 职责 | 入口 |
| --- | --- |
| 进程探测、启动参数、客户端控制与队列 | `IClientService` |
| LCU REST 与公开游戏数据 | `IHttpService` |
| LCU WebSocket 连接与订阅 | `ILeagueClient` |
| 资料、段位、战绩、对局操作与推荐 | `ISummonerService`、`IGameService` |
| 实时对局快照与自动化 | `IMatchService` |
| 游戏静态资源缓存、WPF 主题与语言资源 | `IGameResourceManager`、`IResourceService` |

游戏数据端点见[端点清单](#10-端点清单)。GitHub Releases 的发布、下载与安装见[自动更新](./automatic-updates.md)。

## 2. 连接引导

1. `ClientService` 通过 `Process.GetProcesses()` 查找 `LeagueClientUx`。进程不存在时返回 `0` 或 `null`，不抛异常。
2. 用 WMI 查询 `SELECT CommandLine FROM Win32_Process WHERE ProcessId = {pid}`。用 `CommandLineToArgvW` 拆参数，再按 `=` 建字典。禁止按空格拆分，以兼容含空格的路径。
3. `--app-port` 和 `--remoting-auth-token` 分别提供 HTTPS/WSS 端口和令牌。进程无效、参数缺失或为空时，本次连接失败，由 [WebSocket 连接循环](#5-websocket-事件) 重试。
4. `ILeagueClient` 首次连接成功后，`MatchService` 调用 `IHttpService.Initialize(port, token)`，初始化成功后才发布 `Connected`。连接指纹 `{ProcessId}:{Port}:{Token}` 仅用于内部比较，变化时重新初始化 HTTP 并丢弃旧快照。

## 3. 认证与 TLS

- 初始化时一次构造并复用 `Authorization: Basic base64("riot:" + token)`。`ShouldAuthenticate` 仅允许回环地址且协议、端口与认证基地址一致的请求携带凭据。绝对 URL 和重定向也不得泄漏凭据。
- HTTP 与 `ClientWebSocket` 仅可对回环目标放宽自签名证书校验。其他目标必须通过正常 TLS 校验，禁止全局放行。
- 令牌、完整命令行、含令牌的 URL 不得写入日志或提交到仓库，异常消息不得泄漏令牌。遵守[隐私与脱敏](./player-operation-logging.md#8-隐私与脱敏)。

## 4. HTTP 请求

### 4.1 HttpClient 生命周期

`HttpServiceBase.Initialize(int port, string token)` 是唯一重建入口。端口超出 1–65535 抛 `ArgumentOutOfRangeException`，令牌为空或空白抛 `ArgumentException`。禁止并发重建。锁内原子交换，锁外释放旧客户端。

- `BaseAddress=https://127.0.0.1:{port}/`，默认 HTTP/2.0，超时 60 秒。
- `Accept: application/json`、`Connection: keep-alive`、`User-Agent: LeagueOfLegendsClient/12.7.433.4138 (CEF 91)`。

### 4.2 端点与参数

- LCU REST 端点在服务类顶部集中声明为 `private const string`，使用无前导 `/` 的相对路径和 `{0}` 格式占位符。先查 [REST 清单](#101-lcu-rest) 并复用已有服务。
- GET 参数值由调用方用 `HttpUtility.UrlEncode` 编码，按 `IEnumerable<string>` 传入 `key=value` 片段。`BuildQueryStringFromParameters` 丢弃空白片段，`BuildRelativeUrl` 根据已有查询串选择 `?` 或 `&`。
- `SummonerService.SearchSummonerByName` 拆分完整 `gameName#tagLine`，以 JSON 提交到 `summoners/aliases`。禁止用旧的 `lol-summoner/v1/summoners?name=` 查询单独昵称，以免返回 422。

### 4.3 方法与序列化

| 场景 | `IHttpService` 方法 |
| --- | --- |
| 读取文本或反序列化 | `GetAsync(url, query)` 或 `GetAsync<T>(url, query)`，`T : class, new()` |
| 二进制下载 | `GetByteArrayResponseAsync(HttpMethod.Get, url)` |
| POST，无需或需要读取响应 | `PostAsync(url, body)` 或 `PostAsync<T>(url, body, query)` |
| PUT、PATCH、DELETE | `SendAsync(HttpMethod.Xxx, url, body)` |

LCU 通信统一用 Newtonsoft.Json，禁止混用 `System.Text.Json`。请求体使用 `JsonConvert.SerializeObject(body)`、UTF-8 和 `application/json`。所有发送路径调用 `EnsureSuccessStatusCode()`，失败按[错误处理](#6-错误处理与降级)分层处理。

### 4.4 取消

新接口暴露 `CancellationToken cancellationToken = default` 并透传到底。快照刷新必须可取消。长轮询和自动化等待使用可取消的 `Task.Delay`，禁止 `Thread.Sleep`。

### 4.5 重试策略

通用 HTTP 层不隐式重试。`MatchService` 统一编排自动化，重试次数有限、延迟递增、支持取消。

| 动作 | 尝试时机与条件 |
| --- | --- |
| 自动接受 | 依次延迟 0、500、1500 毫秒 |
| 自动重连 | 依次延迟 0、2、5 秒。每次 POST 前重新执行 `GET lol-gameflow/v1/gameflow-phase` 和 `GET lol-gameflow/v1/session`。仅当两个阶段均为 `Reconnect` 且 `GameflowSession.GameClient.Running == true` 时发送。状态无法确认或已进入结算时禁止发送，进程停止还须取消本阶段剩余尝试 |
| 自动选用或禁用 | 只处理本人的 `isInProgress && !completed` 动作。按配置优先级最多尝试 3 个当前可用候选，禁用时排除队友预选英雄。PATCH 使用对应的 `pick` 或 `ban`，再 POST 到 `/complete` 锁定 |

## 5. WebSocket 事件

新代码统一使用 `ILeagueClient` 和 `LeagueClient`，逐步移除旧的 `IClientListener` / `ClientListener`。

| 环节 | 约定 |
| --- | --- |
| 协议 | `ClientWebSocket` 连接 `wss://127.0.0.1:{port}/`，子协议 `wamp`，凭据 `riot:{token}`。连接后发送 `[5, "OnJsonApiEvent"]`。仅接受三元帧 `[8, "OnJsonApiEvent", { data, eventType, uri }]`，解析为 `OnWebsocketEventArgs`（`dynamic Data`、`string EventType`、`string Uri`），其他帧丢弃。 |
| 启动与重连 | `StartAsync` 启动可重启的循环，返回值只代表首次尝试。连接失败或意外断开后每 2 秒重试，直至 `StopAsync` 取消。后续连接变化由 `OnConnected` / `OnDisconnected` 通知。 |
| 停止 | 取消 CTS，以 `WebSocketCloseStatus.NormalClosure` 关闭连接，等待循环退出。仅此前已连接时发送 `OnDisconnected`。`_lifecycleGate`（`SemaphoreSlim`）串行化启停，重复调用保持幂等、可重入。 |
| 订阅 | 优先用 `Subscribe(uri, action)` 精确匹配 [URI](#102-websocket-订阅-uri)，相同回调去重。ViewModel 销毁时调用 `Unsubscribe(uri, action)`。 |
| 分发 | 启用日志时，先按 [WebSocket 诊断与脱敏规则](./player-operation-logging.md#83-lcu-websocket-订阅事件诊断日志) 记录每个合法帧一次，再分发给 `OnWebsocketEvent` 和 URI 订阅者。逐个隔离回调异常。回调运行在接收线程，更新 UI 须经 Dispatcher 或快照。 |
| 并发 | `_stateSync` 保护连接状态，`_subscriptionsSync` 保护订阅表，嵌套时只允许先状态后订阅。`TaskCompletionSource` 使用 `RunContinuationsAsynchronously`。 |

## 6. 错误处理与降级

| 层级 | 行为 |
| --- | --- |
| `IHttpService` | 未初始化时公开请求方法返回 `default`，不抛异常。调用方容忍空值，用 `IsInitialized` 或 `IMatchService.Current.ConnectionState` 区分离线与无结果 |
| `HttpServiceBase` | 已发送请求的非 2xx 响应抛 `HttpRequestException` |
| 业务服务 | 404、解析失败等可预期错误记 `Log.Error` 并返回 `default`，其他异常向上抛 |
| `MatchService` | 捕获异常，转为快照的 `Error` 或 `DataQuality.Stale`，不得传播到 UI |
| ViewModel | 读取快照和服务结果，捕获异常须记录，不可静默吞错 |

正式代码使用 Serilog，禁止 `Console.WriteLine` 和 `Debug.WriteLine`。诊断与业务事件均受[日志开关、归属及脱敏规则](./player-operation-logging.md)约束。

## 7. 服务组织

- 契约与实现按 `IXxxService` / `XxxService` 配对。接口注释写明端点、LCU 不可用时的返回值和取消支持。
- 在 Shell 的 `App.RegisterTypes` 注册单例（`RegisterSingleton`）。构造注入只依赖服务接口或 `IContainerExtension`，不得自行创建其他服务或持有模块、View 引用。
- `IGameAutomationSettings` 线程安全地持久化自动化开关到 JSON，文件损坏时默认关闭。`IQuickMatchSettings` 用 JSON 保存[上次快速模式](./quick-match-lobbies.md)，变更时通知订阅者。
- 改造进程探测时移除标记为 `[Obsolete]` 的 `ClientService.GetCommandLines`，沿用连接引导中的参数解析方式。

## 8. 快照与状态发布

`MatchService` 是实时对局唯一写入者。用 `CopySnapshot` 创建新实例，发布后保持 `LiveMatchSnapshot` 不可变。UI 只读 `Current`、订阅 `SnapshotChanged`，无需加锁，不另存派生状态。按[连接状态](./client-dependent-navigation.md#导航与连接状态)、`DataQuality`（`Full`、`Partial`、`Stale`）和 `Error` 降级展示。

`_phaseVersion` 和 `_phaseInstance` 单调递增，自动接受和重连按阶段实例去重。跨模块实时状态扩展快照，新实时领域也使用不可变快照、事件和取消令牌，不另建推送机制。

### 8.1 实时阵容分阶段加载

| 阶段 | 己方 | 敌方 |
| --- | --- | --- |
| `ChampSelect` | 仅解析可见成员，每人加载最近 20 场 | 隐藏占位，禁止用提前出现的 gameflow PUUID 查询身份或战绩 |
| `GameStart` | 保留选人阵容 | 保持隐藏，双方均不启动资料查询 |
| `InProgress` | 按 gameflow 阵容复用已加载数据 | 只为首次出现的敌方 PUUID 加载召唤师、段位和最近 20 场 |

- 同一局按 PUUID 跨事件、跨阶段复用成功和失败结果。英雄、技能、位置变化或重复事件不触发重查。失败只标记该玩家，保留整队去重状态，用户主动刷新可清缓存重载。
- 重复的 `/lol-gameflow/v1/gameflow-phase` 原始阶段值不触发全量 HTTP 刷新。`_refreshGate` 只串行化真实刷新，事件须单独去重。

## 9. 资源缓存

- `GameResourceManager` 使用 `Prometheus.Core/ParameterNames` 中的 `Equipments`、`Perks`、`Skins`、`Spells`、`ChampoinIcon`、`ProfileIcon` 等目录常量。仅可在 `LocalResourceDirectory` 内清理，可再生资源删除后应能恢复。
- `File.Exists` 命中直接返回路径，未命中才用 `GetByteArrayResponseAsync` 下载并 `File.WriteAllBytesAsync` 写入。内存元数据在单例生命周期内懒加载，不对非线程安全字段新增跨线程写入。
- 装备、召唤师技能缺图分别回退 `gp_ui_placeholder.png`、`summoner_empty.png`。下载失败记日志并返回 `default`，不得抛到 UI。

## 10. 端点清单

### 10.1 LCU REST

| 相对路径 | 方法与用途 | 服务 |
| --- | --- | --- |
| `data-store/v1/install-dir` | GET 安装目录 | `ClientService` |
| `riotclient/unload`、`riotclient/ux-show`、`riotclient/ux-flash`、`riotclient/ux-minimize` | POST 退出、置前、闪烁、最小化 | `ClientService` |
| `lol-game-queues/v1/queues` | GET 队列数据 | `ClientService` |
| `lol-summoner/v1/current-summoner` | GET 当前账号 | `SummonerService` |
| `lol-summoner/v1/summoners/aliases` | POST `[{gameName, tagLine}]` 搜索 Riot ID | `SummonerService` |
| `lol-summoner/v2/summoners/puuid/{puuid}` | GET 召唤师 | `SummonerService` |
| `lol-ranked/v1/ranked-stats/{puuid}` | GET 段位 | `SummonerService` |
| `lol-match-history/v1/products/lol/{puuid}/matches?begIndex=0&endIndex=19` | GET 最近 20 场。所有调用方固定此窗口，规避 LCU 路径缓存 | `SummonerService` |
| `lol-match-history/v1/games/{gameId}` | GET 单局详情 | `GameService` |
| `lol-collections/v1/inventories/{summonerId}/backdrop` | GET 生涯背景 | `SummonerService` |
| `lol-summoner/v1/current-summoner/summoner-profile` | GET / POST 生涯背景 `{key:"backgroundSkinId", value}` | `GameResourceManager`、`GameService` |
| `lol-summoner/v1/current-summoner/icon` | PUT 头像 | `GameService` |
| `lol-chat/v1/me` | PUT 在线状态、签名、展示段位 | `GameService` |
| `lol-lobby/v2/lobby` | GET 房间，POST 创建训练房、匹配房或切换队列 | `MatchService`、`GameService` |
| `lol-matchmaking/v1/search` | GET 匹配状态 | `MatchService`、`GameService` |
| `lol-matchmaking/v1/ready-check` | GET 就绪检查，POST 子路径 `/accept` 接受 | `MatchService`、`GameService` |
| `lol-champ-select/v1/session` | GET 选人会话 | `MatchService`、`GameService` |
| `lol-champ-select/v1/session/actions/{actionId}` | PATCH 选禁，POST 子路径 `/complete` 锁定 | `GameService`、`MatchService` |
| `lol-champ-select/v1/session/bench/swap/{championId}` | POST 大乱斗替补席交换 | `GameService`、`MatchService` |
| `lol-champ-select/v1/current-champion`、`lol-champ-select/v1/pin-drop-notification` | GET 当前英雄、分边 | `GameService` |
| `lol-champ-select/v1/pickable-champion-ids`、`lol-champ-select/v1/bannable-champion-ids` | GET 可选、可禁英雄列表，仅 404 时回退旧版 | `GameService` |
| `lol-gameflow/v1/gameflow-phase`、`lol-gameflow/v1/session` | GET 对局阶段、完整会话 | `MatchService`、`GameService` |
| `lol-gameflow/v1/reconnect` | POST 重连 | `GameService` |
| `lol-end-of-game/v1/eog-stats-block` | GET 结算统计 | `MatchService`、`GameService` |
| `lol-perks/v1/pages`、`lol-perks/v1/pages/{id}` | GET / POST 列出或新建，PUT / DELETE 按 ID 更新或删除 | `GameService` |
| `lol-perks/v1/currentpage` | GET 当前符文页，确认应用结果 | `GameService` |
| `lol-game-data/assets/v1/champion-summary.json`、`champions/{id}.json` | GET 英雄数据 | `GameResourceManager`、`GameService` |
| `lol-game-data/assets/v1/items.json`、`perks.json`、`summoner-spells.json`、`profile-icons.json` | GET 装备、符文、技能、头像数据 | `GameResourceManager`、`GameService` |
| `lol-game-data/assets/v1/profile-icons/{id}.jpg`、`champion-icons/{id}.png` | GET 二进制图标 | `GameResourceManager` |

### 10.2 WebSocket 订阅 URI

订阅 URI 与 REST 相对路径对应，须加前导 `/` 并精确匹配。

| URI | 触发更新 |
| --- | --- |
| `/lol-summoner/v1/current-summoner` | 当前账号生涯页 |
| `/lol-gameflow/v1/gameflow-phase`、`/lol-gameflow/v1/session` | 阶段快照、对局会话 |
| `/lol-lobby/v2/lobby`、`/lol-matchmaking/v1/search` | 房间、匹配状态 |
| `/lol-matchmaking/v1/ready-check` | 就绪提示与自动接受 |
| `/lol-champ-select/v1/session` | 选人过程 |

### 10.3 外部数据源

以下公共 HTTPS 端点统一通过 `IHttpService` 访问，正常校验证书且不附带 LCU 凭据。用字符串读取并解析 JS/JSONP，禁止直接用 `GetAsync<T>` 反序列化。

| `GameService` 方法 | 数据源与用途 |
| --- | --- |
| `GetChampionRankAsync` | `https://x1-6833.native.qq.com/x1/6833/1061021&3af49f?lane=&tier=&dtstatdate=&ijob=all&gamequeueconfigid=420&championid=666` 国服英雄梯度与胜率 |
| `GetRuneRecommendationsAsync` | `https://lol.qq.com/act/lbp/common/guides/champDetail/champDetail_{id}.js` 英雄克制与峡谷分路推荐 |
| `GetRuneRecommendationsAsync` | `https://www.wegame.com.cn/lol/resources/js/champion/recommend/{id}.js` 大乱斗推荐与峡谷回退 |

## 11. 新增功能检查清单

- [ ] 复用已有端点。新增时同步接口、常量、实现、单例注册与注释，ViewModel 只依赖接口。
- [ ] 检查查询编码、取消透传、未初始化与 404 的返回值、异常记录和凭据保护。
- [ ] 实时订阅成对注册与解除。跨模块共享状态使用快照，验证阶段去重及阵容加载边界。
- [ ] 使用 xUnit 和 Moq 模拟 `IHttpService` 或 `ILeagueClient`，为改动的服务补充测试。
