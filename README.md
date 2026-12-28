![PhotoApp 架构图](photoapp-architecture.svg)

> 交互式架构图（节点可点击跳转源码）：https://fangqiank.github.io/SystemDesignCore/architecture.html

# PhotoApp — 系统设计核心概念 demo（.NET 11）

用Minimal API + EF Core + SQLite 实现的类 Instagram 图片分享应用，
逐条落实系统设计面试的核心概念。每个概念在代码里有注释标号。

## 运行

```bash
cd PhotoApp
dotnet run --urls http://127.0.0.1:5100
# 打开 http://127.0.0.1:5100 → 「登录为 alice」→ 刷 feed、点赞、看右上角 SSE 通知
```

## 概念 → 代码映射

| 视频观点 | 代码位置 |
|---|---|
| REST：资源 + URL + HTTP 方法 | `Program.cs` 顶部的 5 个端点 |
| feed 用 cursor 分页，不用 page number | `FeedService.GetFeedAsync`（`CreatedAt` 做游标，下一页只取更早记录） |
| 不信任客户端身份，userId 从 JWT 取 | `MapPost("/posts")` + JWT Bearer 配置；`MapGet("/notifications/stream")` 的 `?access_token=` 是 EventSource 不能带请求头的标准解法 |
| 默认关系型 + 规范化 | `Models.cs`：`Author` 独立表，`Post` 只存 `AuthorId` |
| 索引按读路径建 | `AppDbContext.OnModelCreating`：`Email` 唯一索引、`(AuthorId, CreatedAt DESC)` 复合索引、`(PostId, UserId)` 唯一约束 |
| 事务：必须同时成功的操作放一起 | 点赞端点：`BeginTransactionAsync` 包住点赞记录 + 计数更新 |
| SSE 优先于 WebSocket（单向推送） | `MapGet("/notifications/stream")` + `NotificationChannel`（`System.Threading.Channels`） |
| cache-aside + 写路径失效缓存 | `FeedService.GetFeedAsync`；点赞后 `feed.Invalidate()` |
| cache stampede：TTL 抖动防集中失效 | `cache.Set` 的 `30 + Random.Shared.Next(10)` 秒 |
| 分片路由：hash(userId) 决定 shard | `ShardRouter.ShardFor`（demo 只路由不真拆库） |
| CAP/一致性：权限检查强一致，feed 容忍旧数据 | `PrivacyReplica`（模拟异步副本）+ `POST /authors/{id}/privacy`（写主库）+ `GET /authors/{id}/posts`（权限，读主库）+ feed 过滤（读副本）+ `GET /authors/{id}/consistency`（观察收敛） |
| 一致性哈希：扩容只迁一小段 vs hash%N 全量搬家 | `Sharding`（环 + 虚拟节点）+ `GET /sharding/rebalance?from=3`（对比迁移比例） |
| 数字估算：估负载 → 对比单机容量 → 决策 | `GET /estimates`（DAU×频次→QPS、帖数×大小→存储增长，每个数带 verdict） |

## 一致性哈希演示（可运行）

同一批 10000 个 key，集群从 N 台扩到 N+1 台，对比两种分配的迁移量：

```bash
curl -s "http://127.0.0.1:5100/sharding/rebalance?from=3&keys=10000"
curl -s "http://127.0.0.1:5100/sharding/rebalance?from=8&keys=10000"
```

实测（理论值 vs hash%N 的 `N/(N+1)` 和环的 `1/(N+1)`）：

| 扩容 | hash%N 实测（理论） | 环实测（理论） |
|---|---|---|
| 3 → 4 | 75.1%（~75%） | **22.3%（~25%）** |
| 8 → 9 | 88.9%（~88.9%） | **9.9%（~11.1%）** |

- `hash%N`：mod 从 N 变 N+1，几乎所有 key 换边 → 全量搬数据
- 环：服务器与 key 都哈希到同一环上，key 顺时针找最近的虚拟节点；新节点的虚拟节点只接管它与前一节点之间的一小段弧。每台服务器 100 个虚拟节点让负载更均匀
- 实现要点：哈希要选撒得开的（`SHA-256` 截 8 字节）。曾用 FNV-1a，在这类短字符串上聚集导致环倾斜（服务器份额 57/28/15、迁移 49%），换 SHA-256 后贴合理论；`string.GetHashCode` 也不行——每进程随机化，不可复现
- 视频同款场景：「8 台集群加 1 台服务器，mod 从 8 变 9，数据几乎全要搬家」——以及"把用户分配到聊天服务器"这类任何 key→节点分配

SPA 里对应「⚖️ 一致性哈希演示」面板的两个按钮（3→4 台 / 8→9 台）。

## 数字估算演示（可运行）

原则：不做 10 分钟不影响设计的精算，也不拍脑袋说"要 100 个分片"——**估出负载，对比单机容量，每个数字推动一个决策**。

```bash
curl -s "http://127.0.0.1:5100/estimates"
# 可调参数：?dau=1e8&feedsPerDay=20&dbQueriesPerFeed=10&photosPerDay=1e6&photoMb=2
```

默认参数（1 亿 DAU × 20 次/天，100 万帖/天 × 2MB）实测：

- **读负载**：2 万 QPS 平均 / 6 万峰值；×10 条查询/次 feed ≈ **20 万 QPS 打到数据库** → 单实例 ~万级小查询/秒扛不住 → 缓存热门结果（`FeedService`）+ 读走副本
- **存储**：1953GB/天 ≈ **696TB/年** → 图片别进数据库：对象存储(S3) 放原图，DB 只存元数据 + 引用，CDN 缓存到用户附近
- 惯例：一天按 **10 万秒**算（不是 86400）——估算要数量级不要精度；峰值按 3 倍留余量
- 反例对照：用户表几百 MB 放哪都行——"不大就不算"，别浪费估算时间

SPA 里对应「🧮 数字估算演示」面板的「算一算」按钮。

## CAP/一致性演示（可运行）

同一个字段（`IsPrivate`），按操作选一致性，而不是给整个系统贴 AP/CP 标签：

- **写路径**：`POST /authors/{id}/privacy?isPrivate=true` 写主库立即生效，副本 5 秒后异步追上（模拟复制滞后）
- **权限检查（强一致）**：`GET /authors/{id}/posts`（viewer 从 JWT 取，想用 bob 视角就签 bob 的 token）读**主库** → 立刻 403。返回里能看到 `replica` 还是旧值 `false` —— 如果拿副本做判断，私密帖子就泄露给陌生人了。宁可错拒，不可错放
- **feed 过滤（最终一致）**：`GET /feed` 用**副本**过滤私密作者 → 私密后约 5 秒内 feed 仍显示其帖子，可接受的陈旧；副本追平后自然消失
- **观察收敛**：`GET /authors/{id}/consistency` 返回 `{primary, replica, converged}`，几秒内从 `converged:false` 变 `true`

SPA 里对应「🛡️ CAP 演示」面板的三个按钮：设为私密 → 立即访问主页（DENIED）→ 主库 vs 副本（看收敛）。

curl 流程：

```bash
TOKEN=$(curl -s -X POST "http://127.0.0.1:5100/auth/token?userId=alice" | python -c "import sys,json;print(json.load(sys.stdin)['token'])")
AUTH="Authorization: Bearer $TOKEN"
curl -s -X POST -H "$AUTH" "http://127.0.0.1:5100/authors/1/privacy?isPrivate=true"
curl -s -H "$AUTH" "http://127.0.0.1:5100/authors/1/posts"                    # viewer=alice 本人 → allowed
curl -s -H "$AUTH" "http://127.0.0.1:5100/authors/1/consistency"          # converged:false
sleep 6
curl -s -H "$AUTH" "http://127.0.0.1:5100/authors/1/consistency"          # converged:true
curl -s -H "$AUTH" "http://127.0.0.1:5100/feed"                           # Alice 的帖子已消失
```

## 面试级注意点（demo 未做，面试要能讲）

- **何时才需要**：缓存别过早加（读得多改得少才缓存）；写入 ~1万+/秒且单实例调优到顶才分片；扩容需 consistent hashing（`ShardRouter` 有标注）
- **CAP/一致性**：demo 只演示主/副两副本；真实多区域还要考虑分区期间选 CP 还是 AP、复制协议（如 Paxos/Quorum）与跨区写延迟——按操作逐个判断，不给整个系统贴 AP/CP 标签
- **估算**：本 demo 数据量一条 SQL 就够；真实规模（1亿 DAU × 20 次/天 ≈ 2万 QPS）才需要缓存 + 读写分离 + 分片
- **长连接是有状态的**：server 挂掉时一批客户端同时重连会打垮新节点，生产要 jitter + 负载均衡
- **SQLite → Postgres**：demo 零依赖用 SQLite；Postgres 的事务/扩展（如 PG Vector）才是生产默认
