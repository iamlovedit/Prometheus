# 自动更新

通过公开 GitHub Releases 发布 `win-x64` 稳定版，无需自建服务、Vercel、R2 或客户端凭据。便携版用文件级增量 ZIP，失败回退全量。MSI 安装只用完整 MSI 升级。发布步骤见[发布指南](../doc/online-updates.md)。

## 检查与交互

- 启动 15 秒后自动检查一次。发现新版仅显示本地化“有更新”，更新成功前保留提示，不自动下载、打开浏览器或弹窗。
- 设置页按“检查更新”→“下载更新”→“重启并更新”逐次点击。检查只提示，下载可取消，准备完成后才允许重启。显示版本、下载类型、进度及本地化错误。取消与 HTTP 超时分别处理，失败不得显示“已是最新”。浏览器 Release 页面是独立的手动下载入口。
- 本地版本取程序集，远端只取 `/repos/<owner>/<repository>/releases/latest` 的 `tag_name`，严格匹配 `v<major>.<minor>.<patch>`。仓库来自构建配置。请求携带 User-Agent、GitHub JSON Accept 和 API version，支持 ETag/304。
- Draft、Prerelease、非法 Tag、全量包缺失或重复、校验信息缺失或无效、下载 URL 非法均拒绝。403、429、5xx、超时、无 Release 和非法 JSON 均视为检查失败。

## 发布协议

稳定 Tag 是发布版本的唯一来源。`RELEASE_VERSION` 注入程序集和 MSI，本地默认值来自 `Directory.Build.props`。

| 产物 | 要求 |
| --- | --- |
| 每次发布 | `Prometheus-<target>-win-x64.zip`、同名 `.sha256` 和 MSI。桌面版为多文件 self-contained，ZIP 根含 `Prometheus.Desktop.exe`、`Prometheus.Updater.exe` |
| 发布目录及全量 ZIP | `prometheus-manifest.json` 含 `schemaVersion=1`、`version`、`runtimeIdentifier=win-x64`、完整 `files`。每项含规范化相对 `path`、`size`、`sha256`，不列清单自身 |
| 可选增量 | 只对最近一个较低稳定版生成 `Prometheus-<base>-to-<target>-win-x64.delta.zip` 和 `.sha256`。仅比全量小时发布，不做链式补丁。无旧版本正常发布全量，旧 ZIP 无清单可计算摘要作基线 |
| 增量 ZIP 内容 | 仅含 `prometheus-delta.json` 和 `files/<path>` 下新增或修改的文件。描述含 `schemaVersion=1`、`baseVersion`、`target`（完整目标清单）、`payloadPaths` |

正文取 `CHANGELOG.md` 完全匹配的非空版本章节。重跑同步资产、标题、正文，强制发布为非草稿、非预发布版本。保留 `master` 的 changelog 同步。

## 下载与校验

- 只从当前仓库和 Tag 的 GitHub Release Asset 通过 HTTPS 下载，不发送 LCU 凭据、用户数据或设备标识。验证包大小和 SHA-256。客户端接受 GitHub `digest` 或唯一的 `.sha256`，两者同时存在须一致。拒绝重复校验文件或非法摘要。
- 在 `%LocalAppData%\Prometheus\Updates\<target>` 保存 `.part`。资产名、大小、预期 SHA-256 一致才允许 Range 续传，任一变化丢弃片段。服务器不支持 Range 时从头下载，不拼接错误区间。用户取消保留可续传数据，不触发回退或安装。
- `%LocalAppData%\Prometheus` 下的配置、日志、资源及下载缓存不进应用清单，更新和卸载均保留。安装根与数据根重叠时拒绝在线安装。

## 安装与恢复

主程序不覆盖自身 DLL。将独立更新器复制到 LocalAppData 临时目录，传入父 PID、当前和目标版本、已校验包或暂存目录。更新器启动失败时主程序不得退出。同一安装目录只允许一个更新器操作，须等父进程退出后再安装。

### 便携版

1. 相邻版本优先用匹配本地基线且更小的增量。跨版本、缺补丁、基础文件缺失或被修改、增量损坏或重建失败时自动改用全量。
2. 在安装目录同一磁盘组装完整暂存目录。仅复用目标清单内的未变文件，逐文件校验大小和 SHA-256。旧 Release 无清单仍可全量安装，须校验 ZIP 摘要、条目路径和入口版本。
3. 拒绝路径逃逸、绝对路径、设备名、不区分大小写的重复路径、文件与目录冲突、符号链接和重解析点（reparse point）。
4. 更新器重新校验暂存目录，再备份并替换，保留一个回滚版本。新主窗口加载后写健康标记，60 秒内未成功或提前退出则恢复并启动旧版。解压、校验或启动失败不得破坏旧安装。

### MSI 安装版

- HKCU 安装记录与当前目录匹配时，页面明确显示 MSI 更新，下载并校验完整新版 MSI，执行 Major Upgrade。不得宣称增量或用 ZIP 替换 Windows Installer 管理的目录。
- 按用户安装，默认目录 `%LocalAppData%\Programs\Prometheus`。可选目录、桌面快捷方式（默认开）和自启动（默认关），完成页可启动。支持 `/qn`，安装和卸载前结束运行实例。

## 验收标准

- [ ] 自动检查不打扰启动。设置页区分网络、限流、超时和取消，更新前提示持续可见，中英文资源键一致。
- [ ] CI 核对 Tag、发布包和校验文件。验证增量仅携带新增与修改文件，重建目录与全量逐文件等价，已删除文件不残留。
- [ ] 验证取消、无效或不支持的 Range、同名同大小但摘要变化、非法路径、增量失败回退及全量失败保留旧版。
- [ ] 验证暂存复验、安装互斥、健康失败回滚和用户数据保留。验证 MSI 安装、升级、卸载及注册状态与程序版本一致，两种安装方式不混用。
