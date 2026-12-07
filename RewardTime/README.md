# 奖励时间

在 Windows 的 **专注计划 → 奖励时间** 查看余额和流水，并兑换已绑定的额度规则。桌面启动时会启动随安装包交付的奖励组件。Android 配套应用用官方 AIDL 接入 Curbox，手机和电脑共用 Windows 上的一份 SQLite 余额。

## 初版规则

| 行为 | 处理 |
| --- | --- |
| 基础娱乐额度 | 原来设在 Curbox 和专注计划里的额度继续按原规则计算。图片中的 20 分钟是建议值。 |
| 每天首次累计 10 分钟有效专注 | 奖励 5 分钟 |
| 每天每累计 25 分钟有效专注 | 再奖励 10 分钟，和当天首次奖励可叠加 |
| Anki 新增卡片 | 每张奖励 1 分钟，此项每天最多 10 分钟，并计入每日总上限 |
| 重要任务 | 先绑定任务和金额，Todoist 报告完成后在界面核验实际成果，每个预设发奖一次 |
| 兑换 | 通常每次 10 分钟。余额严格超过 60 分钟时，Windows 可一次换取 1 到全部余额的任意整数分钟。 |
| 上限和有效期 | 每天最多赚 60 分钟，可用 `--cap` 调整。按北京时间计算，当天获得的券在日终后 7 天到期，先花最早到期的券。 |

有效专注来自答题计时和匹配的 MacroDroid 完成区间。并发或交叉来源的同一时段取时间并集。券以整分钟记账，兑换后按连续自然时间开放，到期后由封锁工具接管。Windows 和 Android 每次兑换分别扣款。

## Windows 使用与构建

1. 打开专注计划侧栏的「奖励时间」。账本、数据来源、流水和附加任务入口都在这个窗口。
2. 需要 Windows 兑换时，在该窗口显式选择一条已有额度规则，点击「绑定额度规则」并用当前使用专注计划的 Windows 账户完成管理员授权。
3. 该规则的基础额度用完后，点击「兑换并临时放行」。只有额度耗尽产生的封锁可用该规则的奖励租约放行，硬排程、其他规则、异常时钟和统计缺口继续由原封锁逻辑处理。规则被编辑后需重新授权绑定。

从源码构建时，在仓库根目录运行以下命令。Python 与 PyInstaller 用于构建，桌面安装包包含奖励组件。

```powershell
py -3 -m pip install -r .\RewardTime\requirements-build.txt
powershell.exe -NoProfile -File .\AI_Cold_Turkey_blocker\scripts\Build-Beta.ps1 -Host -SourceFixtures
```

奖励组件使用当前打开的 Anki 配置，Anki 关闭时选择最近有答题的配置。AnkiDroid 的答卡和新增卡通过现有 Anki 同步到桌面后纳入。数据库和密钥位于 `%LOCALAPPDATA%\RewardTime`，已有账户会继续使用。首次启用制卡计分时，仍在奖励有效期内的新卡也会按每日上限计分。

### 既有数据来源

| 适配器 | 取数和可信度 |
| --- | --- |
| Anki / AnkiDroid | 每分钟检查一次。Anki 打开时读取本机 AnkiConnect 的 `reviews.list` 和 `cards.search`，Anki 关闭时尝试只读 SQLite 的 `revlog` 和 `cards.id`。每题最多计 60 秒。制卡根据实际生成的卡片 ID 去重，编辑现有卡片不会重复发奖。一条笔记生成多张新卡时按实际张数计，同期导入的卡也适用同一上限。 |
| MacroDroid | 在原生窗口导入专注日志。只匹配用户已有宏明确记录的专注开始和结束。计时取决于宏自身的触发和停止条件。 |
| Todoist | 使用官方 `/api/v1/activities` 读取当前用户的完成及重开事件，支持活动日志中的重复任务。可从启动环境的 `REWARDTIME_TODOIST_TOKEN` 提供 API 令牌。勾选只产生自报完成事件，奖励需要预设和核验。 |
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

## 封锁与账户边界

桌面和奖励组件通过进程标准输入输出交换数据。本机的网页入口已移除，主动启用 Android 配对时才监听 HTTPS。Windows 服务校验管理员写入的规则绑定、RSA-PSS 签名与绝对到期时间。余额由当前账户的 SQLite 账本管理，服务只允许绑定的额度规则使用奖励。验证时使用无害目标，先用尽该规则额度，再观察兑换后放行、到期恢复，以及其他规则仍独立执行。

## 架构和测试

- 事件统一为来源、原始事件的摘要、类型、UTC 毫秒时间、持续时间、来源可信度和可选任务摘要。任务状态由预设、报告完成、重开、人工核验等事件投影。
- 账户使用 SQLite 原子事务。双设备并发兑换、奖励过期和券分配可审计。Windows 已扣款的短期租约在文件交付异常后可恢复发布，恢复操作仍绑定原规则。手机通过固定证书指纹的 HTTPS 查询汇总和请求兑换，主机离线时等待恢复连接。
- 主机仅保留为记账所需的最小数据。卡片内容和牌组名称不进入账本，Windows 应用和网站标识仅以摘要存储，Todoist 令牌保留在本机进程环境。未来的预测与 AI 规划可读取汇总或新增来源适配器，无需在封锁组件里加入模型逻辑。
- `Push-Location .\RewardTime; py -3 -m unittest -v; Pop-Location` 运行账本、适配器、HTTP 和签名租约测试。`AI_Cold_Turkey_blocker/scripts/Test-Core.ps1` 运行专注计划回归，包括租约批准和到期恢复。
