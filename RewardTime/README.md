# 奖励时间

奖励主机运行在 Windows。手机和电脑共用一份 SQLite 余额。Android 配套应用用官方 AIDL 接入 Curbox，专注计划继续用自己的浏览器扩展和 AppLocker 执行限制。

## 初版规则

| 行为 | 处理 |
| --- | --- |
| 基础娱乐额度 | 原来设在 Curbox 和专注计划里的额度继续按原规则计算。图片中的 20 分钟是建议值。 |
| 每天首次累计 10 分钟有效专注 | 奖励 5 分钟 |
| 每天每累计 25 分钟有效专注 | 再奖励 10 分钟，和当天首次奖励可叠加 |
| 重要任务 | 先绑定任务和金额，Todoist 报告完成后在界面核验实际成果，每个预设发奖一次 |
| 兑换 | 通常每次 10 分钟。余额严格超过 60 分钟时，Windows 可一次换取 1 到全部余额的任意整数分钟。 |
| 上限和有效期 | 每天最多赚 60 分钟，可用 `--cap` 调整。按北京时间计算，当天获得的券在日终后 7 天到期，先花最早到期的券。 |

有效专注来自答题计时和匹配的 MacroDroid 完成区间。并发或交叉来源的同一时段取时间并集。券以整分钟记账，兑换后按连续自然时间开放，到期后由封锁工具接管。Windows 和 Android 每次兑换分别扣款。

## 启动主机和查看余额

Windows 安装 Python 3.11 或更高版本。在仓库根目录运行以下命令。

```powershell
py -3 -m pip install -r .\RewardTime\requirements.txt
py -3 .\RewardTime\server.py --anki-auto
```

安装依赖后，也可以用 `Start-Rewards.cmd` 启动。打开 [本机奖励时间界面](http://127.0.0.1:18765)。`--anki-auto` 优先选择当前打开的 Anki 配置，Anki 关闭时选择最近有答题的配置。也可用 `--anki <collection.anki2 的路径>` 显式选择。AnkiDroid 的答题通过现有 Anki 同步到桌面后纳入。数据库和密钥默认位于 `%LOCALAPPDATA%\RewardTime`，可用 `--data` 为测试另建一个账户目录。

### 既有数据来源

| 适配器 | 取数和可信度 |
| --- | --- |
| Anki / AnkiDroid | 每分钟检查一次。Anki 打开时用本机 AnkiConnect 的 `reviews.list` 读取答题时间和用时，其余时候尝试只读数据库的 `revlog`。过滤手动调度记录，每题最多计 60 秒。答题记录证明发生过操作，学习质量仍需结合实际成果。 |
| MacroDroid | 在网页粘贴现有日志，或用 `--macro-log <文件> --macro-pattern <表达式>` 每分钟读取。只匹配用户已有宏明确记录的专注开始和结束。计时取决于宏自身的触发和停止条件。 |
| Todoist | 使用官方 `/api/v1/activities` 读取当前用户的完成及重开事件，支持活动日志中的重复任务。通过环境变量 `REWARDTIME_TODOIST_TOKEN` 提供单独的 API 令牌。勾选只产生自报完成事件，奖励需要预设和核验。 |
| Windows 专注计划 | 复用正在运行的本地 `GetActivities` 管道，读取已观测的应用和网站活动。应用和网页口径可能重叠，活动仅用于观测与后续规划。 |

MacroDroid 的时间戳用带偏移的 ISO 8601。单行包含完整区间时，用 Python 命名分组 `start` 和 `end`。开始和结束分行时，用 `phase`（值 `start` 或 `end`）和 `time`，存在并行计时时再加 `session`。也可直接导入以下结构的 JSONL，每行一条。

```json
{"type":"focus_completed","start":"2026-12-04T09:00:00+08:00","end":"2026-12-04T09:25:00+08:00"}
```

## Android 和 Curbox 7-fdroid

1. 安装 `android/build/RewardTime-debug.apk`。构建需要 JDK 17+、Android SDK Platform 35、Build Tools 35.0.0，运行 `pwsh -File .\RewardTime\android\Build.ps1 -Jdk <JDK目录>`。同一安装的后续更新应使用同一签名密钥。
2. 手机和 Windows 连到同一私有网络。用 `py -3 .\RewardTime\server.py --anki-auto --android-bind <电脑的局域网 IPv4>` 启用配对端口，在 Android 应用中输入主机地址、令牌和证书 SHA-256 指纹。如果 Windows 防火墙提示联网，选择私有网络。
3. 在 Curbox 启用 API，回到奖励时间点「注册 Curbox 兑换条件」，选择正确的 Curbox 安装并通过原生授权。注册完成后，先新建一条只覆盖无害测试应用的单独 Curbox 规则，打开警告页，在自定义解锁条件中选择「兑换 10 分钟奖励时间」，设置固定开放 10 分钟，关闭「每次打开」解锁模式。
4. 等测试应用被规则封锁，再从拦截页发起兑换。验证余额减少 10 分钟、应用可访问，随后 Curbox 恢复拦截。

Curbox 7 的 Provider 请求只带条件 ID 和临时请求 ID。签名、请求来源和余额校验通过后，配套应用回传批准。群组、目标应用和实际开放时长由 Curbox 管理，结果接口没有接收任意分钟数的字段，也没有最终开放成功的回执。测试规则需先配置为固定 10 分钟；其他规则同时匹配时仍可拦截。若请求结果因旋转、撤销授权或规则变化被拒，流水只能确认配套应用已批准并扣款。相同请求的短时重试复用原扣款。

[Curbox 7 AIDL 指南](https://github.com/curbox-app/curbox-android/blob/7/CURBOX_API.md) · [Curbox 7 apitester](https://github.com/curbox-app/curbox-android/tree/7/apitester) · [Todoist 活动接口](https://developer.todoist.com/api/v1/#tag/Activity)

## Windows 封锁适配

`--list-windows` 只读列出正在运行的专注计划安装与有额度的规则。Windows 兑换需要部署包含 `RewardStatus` 的候选服务，并对一个具体规则启用适配。先在独立的专注计划测试安装和无害应用上验证。现有安装继续采用原配置。

```powershell
powershell.exe -NoProfile -File .\AI_Cold_Turkey_blocker\scripts\Build-Beta.ps1 -Host -SourceFixtures
py -3 .\RewardTime\server.py --list-windows
py -3 .\RewardTime\server.py --run-id <测试安装ID> --prepare-windows <测试额度规则UUID>
```

最后一条命令生成 `reward-bridge.proposed.json`。在测试安装中由管理员将它放到对应 `%ProgramData%\AICT-Beta-<安装ID>`，命名为 `reward-bridge.json`。文件需由 Administrators 或 SYSTEM 持有，并只允许它们写入，权限可参照同目录的 `config.json`。候选服务重新启动后加载该配置。把测试规则的基础额度用完，再从网页兑换。检查应用或网站恢复访问、余额减少，以及到期后的重新拦截。

服务校验 RSA-PSS 签名、规则编号和到期时间。只在采集和时钟正常、封锁原因仅为该规则额度耗尽时接受租约。排程、持续封锁、重叠规则、统计缺口和其他专注模式仍可限制访问。基础额度计数和规则配置继续由原服务管理。关闭适配时，由管理员在测试安装移走 `reward-bridge.json` 后重启测试服务。

## 架构和测试

- 事件统一为来源、原始事件的摘要、类型、UTC 毫秒时间、持续时间、来源可信度和可选任务摘要。任务状态由预设、报告完成、重开、人工核验等事件投影。
- 账户使用 SQLite 原子事务。双设备并发兑换、奖励过期和券分配可审计。Windows 已扣款的短期租约在文件交付异常后可恢复发布，恢复操作仍绑定原规则。手机通过固定证书指纹的 HTTPS 查询汇总和请求兑换，主机离线时等待恢复连接。
- 主机仅保留为记账所需的最小数据。卡片内容和牌组名称不进入账本，Windows 应用和网站标识仅以摘要存储，Todoist 令牌保留在本机进程环境。未来的预测与 AI 规划可读取汇总或新增来源适配器，无需在封锁组件里加入模型逻辑。
- `Push-Location .\RewardTime; py -3 -m unittest -v; Pop-Location` 运行账本、适配器、HTTP 和签名租约测试。`AI_Cold_Turkey_blocker/scripts/Test-Core.ps1` 运行专注计划回归，包括租约批准和到期恢复。
