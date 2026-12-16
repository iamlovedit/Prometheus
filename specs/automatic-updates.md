# 自动更新规范

> 用户已确认采用文件级增量更新 + 全量回退（2026-10-08）。使用 GitHub Releases 发布 stable / win-x64 self-contained 程序，独立更新器负责安装与失败恢复；不依赖自建服务、Vercel、R2 或客户端凭据。

## 检查与交互

- 远端版本仅取公开 GitHub Releases API `/repos/<owner>/<repository>/releases/latest` 的 tag_name，严格 v<major>.<minor>.<patch>；本地版本取程序集。owner/repository 来自构建配置。
- 请求含 User-Agent、GitHub JSON Accept 和 API version，支持 ETag/304。拒绝 Draft、Prerelease、非法 Tag、缺失/重复全量资产或校验文件、非法摘要/下载 URL；403、429、5xx、超时、无 Release 和非法 JSON 为检查失败。
- 启动后 15 秒仅自动检查一次并显示本地化“有更新”；不主动下载、打开浏览器或弹窗。
- 设置页依次提供“检查更新”“下载更新”“重启并更新”；检查发现版本后仅提示，下一次点击才下载。显示版本、下载类型、进度、可见中英文错误，下载可取消。错误不误报最新版本；用户取消与 HTTP 超时分别处理。
- 浏览器 Release 页面作为单独的手动下载入口。

## 发布协议

- 稳定 Tag 是版本唯一来源，RELEASE_VERSION 注入程序集/MSI；本地默认版本来自 Directory.Build.props。
- 每个 Release 含 Prometheus-<target>-win-x64.zip、同名 .sha256 和 MSI；桌面程序为非 single-file、多文件、self-contained，ZIP 根含 Prometheus.Desktop.exe 和 Prometheus.Updater.exe。
- 发布目录/全量 ZIP 包含 prometheus-manifest.json：schemaVersion=1、version、runtimeIdentifier=win-x64、完整 files；每项含规范化相对 path、size、sha256。清单自身不列入 files。
- 为最近一个较低稳定版本生成 Prometheus-<base>-to-<target>-win-x64.delta.zip 及 .sha256；无旧版本正常发布全量，不做链式补丁。增量仅在比全量小时发布。
- 增量 ZIP 仅含 prometheus-delta.json 及 files/<path> 下新增/修改文件。描述含 schemaVersion=1、baseVersion、target（完整目标清单）、payloadPaths。未变文件从本地复用，目标清单未列出的旧文件不进入新目录。
- 包大小和 SHA-256 必须验证；支持 GitHub digest 或唯一 .sha256，同时存在必须一致。下载 URL 为 HTTPS、当前仓库/Tag 的 GitHub Release Asset；不发送 LCU 凭据、用户数据或设备标识。
- 发布时从 CHANGELOG.md 的完全匹配、非空版本章节生成正文；重跑同步资产、标题、正文，并强制非 Draft/Prerelease；master changelog 同步保持有效。
- CI 验证增量重建目录与目标目录逐文件等价；旧 ZIP 缺清单时可计算摘要作为增量基线。

## 下载、回退和安装

- 相邻版本优先选择匹配本地基础版本且更小的增量。跨版本、缺补丁、本地基础文件缺失/修改、增量损坏或重建失败自动回退全量；用户取消不触发回退。
- 下载到 %LocalAppData%\Prometheus\Updates\<target> 的 .part，支持取消/Range 续传；不接受 Range 时从头下载。续传身份包含资产名、大小和预期 SHA-256；变化时丢弃片段。
- 下载后在安装目录同一磁盘组装完整暂存目录并逐文件校验大小/SHA-256；仅准备完成后允许“重启并更新”。旧 Release 无清单时仍可全量，验证 ZIP 摘要、条目路径、入口版本；新发布必须带清单。
- 主程序不覆盖自身 DLL。更新器复制到 LocalAppData 临时目录，接收父 PID、当前/目标版本及已校验包/暂存目录；等待父 PID 退出后重新验证暂存目录，再备份/替换。安装互斥，禁止两个更新器操作同一目录。
- 保留一个回滚版本；新主窗口加载后写健康标记。60 秒内未成功/提前退出时恢复并启动旧版。解压、校验、启动失败不破坏旧安装。更新器启动失败不能退出主程序。
- 配置、日志、资源/下载缓存位于 %LocalAppData%\Prometheus，不属于应用清单，不被更新/卸载删除。安装根与数据根重叠时拒绝在线安装。
- MSI 安装用户采用兼容策略：识别与当前目录匹配的 HKCU 安装记录，下载校验完整新版 MSI 并运行 Major Upgrade，不用 ZIP 替换 Windows Installer 管理目录；页面明确显示 MSI 更新方式，不宣称增量。便携版使用增量/全量 ZIP。
- MSI per-user 安装到 LocalAppData\Programs\Prometheus，可选择目录/桌面快捷方式/自启动；默认桌面开启、自启动关闭，完成页可启动。支持 /qn，安装/卸载前结束运行实例，不删除用户数据。

## 验收标准

- 相邻版本只下载新增/改变文件；未变文件复用、删除正确；重建目录与全量等价。增量不可用/校验失败自动回退全量；全量失败保持旧版可运行。
- 取消保留可续传数据、不切换安装；无 Range、错误 Range、同名同大小资产摘要变化安全处理。
- 拒绝路径逃逸、绝对路径、设备名、大小写重复、文件/目录冲突、符号链接/reparse point；只复用目标清单授权文件。
- 网络、限流、超时在设置页本地化显示；自动检查不干扰启动；成功前保留“有更新”。
- 更新器重新校验暂存目录；并发更新互斥；健康失败回滚；用户数据保留。
- MSI 注册状态/程序文件通过 Major Upgrade 一致更新；便携版使用增量 ZIP；两种安装方式不混用。
- 发布全量/增量/校验文件与 Tag 一致；验证增量重建和 MSI 安装升级卸载，中英文资源键对齐。
