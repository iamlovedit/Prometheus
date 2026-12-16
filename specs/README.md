# 规格索引

改动前读完所有适用规格，完成后对照验收标准检查实现和测试。需求与规格冲突时，先说明差异并请用户确认。

| 通用约定 | 适用范围 |
| --- | --- |
| [后端约定](./backend-conventions.md) | `src/Services/`、LCU 与外部数据访问、自动化重试、对局快照和阵容加载 |
| [玩家操作与诊断日志](./player-operation-logging.md) | 手动与自动操作、事件诊断、日志开关、脱敏、筛选和保留 |
| [LCU 依赖页面导航](./client-dependent-navigation.md) | 侧栏、托盘、事件与自动导航，断线和重连时的页面去留 |

| 功能规格 | 适用范围 |
| --- | --- |
| [战绩查询与快速预览](./summoner-match-search.md) | Riot ID 搜索、生涯抽屉、玩家跳转、最近 20 场战绩 |
| [快速匹配与赛后结算](./quick-match-lobbies.md) | 主页和托盘快速开始、切换队列、结算统计、再来一局 |
| [选人伴随窗口](./lcu-champion-select-companion.md) | 窗口吸附、队友战绩、自动选禁与换英雄、推荐符文、开局恢复主窗口 |
| [自动更新](./automatic-updates.md) | GitHub Releases、增量与全量 ZIP、MSI 升级、校验和回滚 |
