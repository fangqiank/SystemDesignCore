using System.Collections.Concurrent;
using System.Net.ServerSentEvents;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

// 概念②：关系型数据库。SQLite 仅因 demo 零依赖；生产默认 Postgres
var dbPath = Path.Combine(builder.Environment.ContentRootPath, "photoapp.db");
builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={dbPath}"));

// 概念④：缓存。demo 用内存缓存模拟 Redis cache-aside；生产替换为 IDistributedCache + Redis
builder.Services.AddMemoryCache();

// 概念①：JWT — 服务端签发、服务端验签，客户端无法伪造 userId
var jwtKey = new SymmetricSecurityKey(
    Encoding.UTF8.GetBytes(builder.Configuration["Jwt:Key"] ?? "demo-signing-key-0123456789abcdef"));
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false; // 保留原始 "sub" claim，不做默认映射
        // EventSource 无法带 Authorization 头，SSE 端点允许 ?access_token=
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                var t = ctx.Request.Query["access_token"];
                if (t.Count > 0 && ctx.Request.Path.StartsWithSegments("/notifications/stream"))
                    ctx.Token = t;
                return Task.CompletedTask;
            },
        };
        o.TokenValidationParameters = new TokenValidationParameters
        {
            IssuerSigningKey = jwtKey,
            ValidateIssuerSigningKey = true,
            ValidateIssuer = false,
            ValidateAudience = false,
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddSingleton<NotificationChannel>();
builder.Services.AddSingleton<PrivacyReplica>();
builder.Services.AddScoped<FeedService>();

var app = builder.Build();

// 前端 SPA：wwwroot 单文件，无构建链。生产规模变大时再换 React/Vite
app.UseFileServer();

app.UseAuthentication();
app.UseAuthorization();

// ---------- 概念①：API 设计 ----------
// 默认 REST：资源 + URL + HTTP 方法。面试里 4~5 个端点 2 分钟画完就够。
//   POST /auth/token            登录取 token（demo 省略密码校验）
//   POST /posts                 发帖
//   GET  /feed                  刷 feed（cursor 分页）
//   POST /posts/{id}/likes      点赞（事务 + SSE 推送）
//   GET  /notifications/stream  实时通知（SSE）

app.MapPost("/auth/token", (string userId) =>
{
    var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Claims = new Dictionary<string, object> { ["sub"] = userId },
        SigningCredentials = new SigningCredentials(jwtKey, SecurityAlgorithms.HmacSha256),
        Expires = DateTime.UtcNow.AddHours(1),
    });
    return Results.Ok(new { token });
});

// userId 从 JWT 取 —— 概念①安全铁律：不能信任客户端传来的身份，
// 如果允许 body/query 里传 userId/email，任何人改个 ID 就能冒充别人发帖。
app.MapPost("/posts", async (CreatePostRequest req, ClaimsPrincipal user, AppDbContext db) =>
{
    var userId = UserId(user);
    var author = await db.Authors.FirstOrDefaultAsync(a => a.UserId == userId);
    if (author is null) return Results.NotFound("author profile not found");

    db.Posts.Add(new Post { AuthorId = author.Id, Caption = req.Caption, CreatedAt = DateTime.UtcNow });
    await db.SaveChangesAsync();
    return Results.Created();
}).RequireAuthorization();

app.MapGet("/feed", async (string? cursor, FeedService feed) => Results.Ok(await feed.GetFeedAsync(cursor)));

// ── 概念⑥：CAP / 一致性 — 同一份数据（IsPrivate），按操作选一致性 ──
// 写路径：主库立即生效；副本延迟 5s 异步同步（模拟复制滞后）。顺带失效 feed 缓存。
app.MapPost("/authors/{id}/privacy", async (int id, bool isPrivate, AppDbContext db, PrivacyReplica replica, FeedService feed) =>
{
    var author = await db.Authors.FindAsync(id);
    if (author is null) return Results.NotFound();
    author.IsPrivate = isPrivate;
    await db.SaveChangesAsync();
    feed.Invalidate();
    replica.Schedule(id, isPrivate);
    return Results.Ok(new { author.Id, author.IsPrivate, replicaLag = "~5s" });
}).RequireAuthorization();

// 权限检查：强一致（CP 侧）— 读主库。viewer 从 JWT 取（想用 bob 视角就签 bob 的 token）。
// 对比返回里的 replica：头几秒它还是旧值 false，如果拿副本做权限判断，
// Alice 的私密帖子就泄露给陌生人了。宁可错拒，不可错放。
app.MapGet("/authors/{id}/posts", async (int id, ClaimsPrincipal user, AppDbContext db, PrivacyReplica replica) =>
{
    var author = await db.Authors.FindAsync(id);
    if (author is null) return Results.NotFound();
    var viewer = UserId(user);
    var allowed = !author.IsPrivate || viewer == author.UserId; // 主库值，写完立即生效
    var posts = await db.Posts.Where(p => p.AuthorId == id)
        .OrderByDescending(p => p.CreatedAt).Take(5)
        .Select(p => new { p.Id, p.Caption }).ToListAsync();
    return allowed
        ? Results.Ok(new { decision = "allowed", consistency = "primary(强一致)", posts })
        : Results.Json(new
        {
            decision = "denied",
            consistency = "primary(强一致)",
            primary = author.IsPrivate,
            replica = replica.IsPrivate(id), // 滞后值，仅作对照展示
            note = "若按副本判断会错误放行 → 泄露私密内容",
        }, statusCode: 403);
}).RequireAuthorization();

// 对照端点：观察副本收敛 — 头几秒 primary/replica 不一致，之后追平（最终一致）
app.MapGet("/authors/{id}/consistency", async (int id, AppDbContext db, PrivacyReplica replica) =>
{
    var primary = (await db.Authors.FindAsync(id))?.IsPrivate;
    if (primary is null) return Results.NotFound();
    var rep = replica.IsPrivate(id);
    return Results.Ok(new { primary, replica = rep, converged = primary == rep });
}).RequireAuthorization();

// ── 概念⑤续：一致性哈希 — 扩容时谁要搬家 ──
// 同一批 key 从 N 台扩到 N+1 台：hash%N 几乎全部迁移，环上只有新节点接管的一小段。
// 哈希函数要选撒得开的（SHA-256 截断）：FNV-1a 在短字符串上聚集，环会倾斜；
// string.GetHashCode 也不行——每次进程启动随机化，结果不可复现。
app.MapGet("/sharding/rebalance", (int from, int keys = 10000) =>
{
    var to = from + 1;
    var keyList = Enumerable.Range(0, keys).Select(i => $"user-{i}");

    var naiveMoved = 0; var ringMoved = 0;
    var ringFrom = Sharding.BuildRing(from);
    var ringTo = Sharding.BuildRing(to);
    foreach (var k in keyList)
    {
        if (Sharding.ModuloShard(k, from) != Sharding.ModuloShard(k, to)) naiveMoved++;
        if (Sharding.RingShard(k, ringFrom) != Sharding.RingShard(k, ringTo)) ringMoved++;
    }
    return Results.Ok(new
    {
        keys, from, to,
        naive = new { moved = naiveMoved, ratio = naiveMoved * 1.0 / keys, expected = $"~{from}/{to}，扩容几乎全量搬家" },
        ring = new { moved = ringMoved, ratio = ringMoved * 1.0 / keys, expected = $"~1/{to}，只有新节点与前一个节点之间的一小段要挪" },
        virtualNodesPerServer = Sharding.VirtualNodes,
    });
});

// ── 概念⑧：数字估算（back-of-envelope）— 算出来的每个数都要推动一个设计决策 ──
// 10万秒/天 而不是 86400：估算要的是数量级，不是精确值。
app.MapGet("/estimates", (double dau = 100_000_000, int feedsPerDay = 20,
    int dbQueriesPerFeed = 10, long photosPerDay = 1_000_000, int photoMb = 2) =>
{
    const int secondsPerDay = 100_000;
    var feedQps = dau * feedsPerDay / secondsPerDay;
    var peakQps = feedQps * 3; // 峰值按 3 倍留余量
    var dbQps = feedQps * dbQueriesPerFeed;
    var gbPerDay = photosPerDay * photoMb / 1024;
    var tbPerYear = gbPerDay * 365 / 1024;
    return Results.Ok(new
    {
        inputs = new { dau, feedsPerDay, dbQueriesPerFeed, photosPerDay, photoMb },
        read = new
        {
            feedQpsAvg = feedQps,
            feedQpsPeak = peakQps,
            dbQueriesPerSecond = dbQps,
            verdict = $"×{dbQueriesPerFeed} 查询 ≈ {dbQps / 10000:0}万 QPS 打到数据库；" +
                      "单实例调优的库 ~万级小查询/秒 → 扛不住 → 缓存热门结果 + 读走副本（见 FeedService）",
        },
        storage = new
        {
            gbPerDay,
            tbPerYear,
            verdict = $"{gbPerDay:0}GB/天 ≈ {tbPerYear:0}TB/年：图片别进数据库 — " +
                      "对象存储(S3) 放原图，DB 只存帖子元数据 + 图片引用，CDN 缓存到用户附近",
        },
    });
});

app.MapPost("/posts/{id}/likes", async (long id, ClaimsPrincipal user, AppDbContext db, NotificationChannel notify, FeedService feed) =>
{
    var userId = UserId(user);

    // 概念②：事务（ACID）— 点赞记录和计数更新必须同时成功。
    // 没有事务时，一半成功一半失败：计数 +1 但点赞记录丢失，数据悄悄损坏。
    await using var tx = await db.Database.BeginTransactionAsync();
    var post = await db.Posts.Include(p => p.Author).FirstOrDefaultAsync(p => p.Id == id);
    if (post is null) return Results.NotFound();
    if (await db.Likes.AnyAsync(l => l.PostId == id && l.UserId == userId))
        return Results.Conflict("already liked");

    db.Likes.Add(new Like { PostId = id, UserId = userId, CreatedAt = DateTime.UtcNow });
    post.LikeCount++;
    await db.SaveChangesAsync();
    await tx.CommitAsync();
    feed.Invalidate(); // 概念④：写路径必须失效缓存，否则客户端继续读到旧的点赞数

    // 概念③：SSE — 单向推送优先于 WebSocket；作者在线时立刻收到 "有人赞了你"
    notify.Publish(post.Author.UserId, new Notification(userId, post.Id, post.Caption, DateTime.UtcNow));

    // 概念⑤：分片路由示意 — 点赞是典型高频写入；hash(userId) 决定写哪个 shard。
    // demo 不真分库，只暴露路由决策：按 userId 分片让"某人的点赞"落在同一 shard，
    // 代价是跨用户的 trending 查询要扫全部 shard 再合并。
    // 用稳定哈希（Sharding.Hash64）：GetHashCode 每次进程随机化，重启会换分片。
    var shard = (int)(Sharding.Hash64(userId) % 4);
    return Results.Ok(new { shard, post.LikeCount });
}).RequireAuthorization();

// 概念③：SSE 通知流 — 一次 HTTP 请求，服务端保持响应打开，事件来了往下写。
// 不用轮询；只有真正需要"双向实时"（聊天、协同编辑）才升级到 WebSocket。
// 长连接是有状态的：server 挂掉会有一批客户端同时重连，生产要加 jitter + 负载均衡。
app.MapGet("/notifications/stream", (ClaimsPrincipal user, NotificationChannel notify, CancellationToken ct) =>
{
    var userId = UserId(user);
    var ch = notify.Subscribe(userId);
    ct.Register(() => notify.Unsubscribe(userId, ch)); // 断开时清理，防 channel 泄漏
    return TypedResults.ServerSentEvents(ReadNotifications(ch.Reader, ct));
}).RequireAuthorization();

static async IAsyncEnumerable<SseItem<Notification>> ReadNotifications(
    ChannelReader<Notification> reader, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
{
    await foreach (var n in reader.ReadAllAsync(ct))
        yield return new SseItem<Notification>(n, "like");
}

static string UserId(ClaimsPrincipal user) =>
    user.FindFirst("sub")?.Value ?? throw new UnauthorizedAccessException("no sub claim");

// 建表 + 种子数据（demo 级：EnsureCreated，生产用迁移）
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    if (!db.Authors.Any())
    {
        var alice = new Author { Email = "alice@demo.dev", DisplayName = "Alice", UserId = "alice" };
        db.Authors.Add(alice);
        for (var i = 0; i < 30; i++)
            db.Posts.Add(new Post
            {
                Author = alice,
                Caption = $"photo #{i}",
                CreatedAt = DateTime.UtcNow.AddMinutes(-i), // 递减时间戳：模拟 feed 顶部不断有新帖
            });
        db.SaveChanges();
    }
}

app.Run();

// ---- 请求体 ----
record CreatePostRequest(string Caption);

// ============================================================
// 概念④：缓存 — cache-aside + 防击穿
// ------------------------------------------------------------
// cache-aside：先查缓存 → 未命中查库 → 写回缓存带 TTL → 返回。
// 只缓存"读得多、改得少"的数据；写路径记得失效缓存，否则读到旧数据。
// stampede（击穿）：热点 key 过期瞬间，所有请求同时砸到数据库。
// 缓解：TTL 加随机抖动，让一批 key 错开失效；更大流量时升级为概率性提前刷新。
// ============================================================
class FeedService(AppDbContext db, IMemoryCache cache, PrivacyReplica replica)
{
    public async Task<FeedPage> GetFeedAsync(string? cursor, int pageSize = 20)
    {
        var cacheKey = $"feed:{cursor ?? "head"}";
        if (cache.TryGetValue(cacheKey, out FeedPage? hit)) return hit!;

        // 概念④「游标分页」：cursor 是上一页最后一条的时间戳，
        // 下一页只取严格更早的记录。新帖不断插到顶部时，
        // page number 会翻页重复，cursor 不会。
        var cutoff = cursor is null ? DateTime.MaxValue : new DateTime(long.Parse(cursor));

        var items = await db.Posts
            .OrderByDescending(p => p.CreatedAt)
            .Where(p => p.CreatedAt < cutoff)
            .Take(pageSize + 1) // 多取一条判断还有没有下一页
            .Select(p => new FeedItem(p.Id, p.AuthorId, p.Caption, p.Author.DisplayName, p.CreatedAt, p.LikeCount))
            .ToListAsync();

        // 概念⑥：feed 过滤读副本（可能滞后 ~5s）— 私密作者的帖子晚几秒消失可接受（AP 侧）。
        // ponytail: 先取后过滤，页面可能偶尔短一两行；精确分页需把副本状态进库，demo 不值得
        items = items.Where(i => !replica.IsPrivate(i.AuthorId)).ToList();

        var hasMore = items.Count > pageSize;
        if (hasMore) items.RemoveAt(pageSize);

        var page = new FeedPage(
            items,
            hasMore ? items[^1].CreatedAt.Ticks.ToString() : null);

        cache.Set(cacheKey, page, TimeSpan.FromSeconds(30 + Random.Shared.Next(10))); // 抖动防 stampede
        return page;
    }

    // ponytail: 只失效 feed:head（首屏）；深翻页的 cursor key 让 TTL 自然过期，省掉维护全部 key 的复杂度
    public void Invalidate() => cache.Remove("feed:head");
}

// ============================================================
// 概念⑤：写入扩展 — 分片路由
// ------------------------------------------------------------
// 触发条件：写入 ~1万+/秒 且单实例调优到顶，才考虑分片；
// 几个 TB 的存储量本身不构成分片理由。先算账再拆库。
// 路由函数内联在点赞端点里（Sharding.Hash64 % 4），扩容要挪全量数据，
// 见 Sharding 的一致性哈希演示。
// ============================================================

// ============================================================
// 概念⑤续：一致性哈希（consistent hashing）
// ------------------------------------------------------------
// hash%N 的问题：N 变成 N+1 后 mod 全变，几乎所有 key 要迁移。
// 环的解法：服务器和 key 都哈希到同一个环上，key 顺时针找最近的虚拟节点；
// 加节点只接管「新节点与前一个节点之间」的一小段（~1/(N+1)）。
// 虚拟节点让每台服务器切出多段弧，负载更均匀。
// 同样适用于"把用户分配到聊天服务器"这类任何 key→节点的分配。
// ponytail: List.Find 线性查找足够；节点多到查询成瓶颈时换排序数组 + 二分
// ============================================================
static class Sharding
{
    public const int VirtualNodes = 100;

    // SHA-256 前 8 字节当 64 位哈希：分布均匀 + 跨进程稳定
    public static ulong Hash64(string s) =>
        BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(s)), 0);

    public static int ModuloShard(string key, int n) => (int)(Hash64(key) % (ulong)n);

    public static List<(ulong Pos, int Server)> BuildRing(int n) =>
        Enumerable.Range(0, n)
            .SelectMany(s => Enumerable.Range(0, VirtualNodes)
                .Select(v => (Hash64($"shard-{s}-v{v}"), s)))
            .OrderBy(r => r.Item1)
            .ToList();

    public static int RingShard(string key, List<(ulong Pos, int Server)> ring)
    {
        var pos = Hash64(key);
        var idx = ring.FindIndex(r => r.Pos >= pos); // 顺时针找第一个 >= key 位置的虚拟节点
        return idx >= 0 ? ring[idx].Server : ring[0].Server; // 没有更靠后的 → 绕环回到最小位置
    }
}

// 概念③：SSE 通知通道 — System.Threading.Channels（BCL 自带，无外部依赖）
class NotificationChannel
{
    private readonly ConcurrentDictionary<string, Channel<Notification>> _map = new();
    public Channel<Notification> Subscribe(string userId) =>
        _map.GetOrAdd(userId, _ => Channel.CreateUnbounded<Notification>());
    // ponytail: 同一 userId 多会话共享一个 channel，一个断连会整体移除；
    // 多会话场景需按 channel 实例引用计数，demo 单会话不值得
    public void Unsubscribe(string userId, Channel<Notification> ch) =>
        _map.TryRemove(new KeyValuePair<string, Channel<Notification>>(userId, ch));
    public void Publish(string userId, Notification n)
    {
        if (_map.TryGetValue(userId, out var ch)) ch.Writer.TryWrite(n);
    }
}

// ============================================================
// 概念⑥：CAP / 一致性 — 模拟"异步复制的只读副本"
// ------------------------------------------------------------
// 同一个字段（IsPrivate），按操作选一致性：
//   权限检查 → 读主库，宁可拒绝不可泄露（强一致）
//   feed 过滤 → 读副本，容忍几秒旧数据（最终一致）
// 不是给整个系统贴 AP/CP 标签，而是逐操作决定。
// ponytail: 单字段内存副本，仅演示收敛时序；真实系统是独立数据节点 + 复制协议
// ============================================================
class PrivacyReplica
{
    private readonly ConcurrentDictionary<long, bool> _data = new();
    private readonly ConcurrentDictionary<long, bool> _latest = new();

    public bool IsPrivate(long authorId) => _data.TryGetValue(authorId, out var v) && v;

    // 复制永远收敛到最后一次写：_latest 只存最新值（同步写，顺序与调用一致），
    // 到点的任务 TryRemove 拿走最新值复制；拿到旧任务落空的直接空跑，
    // 不会出现"先写的值后复制、覆盖新值"的乱序回退。
    public void Schedule(long authorId, bool v)
    {
        _latest[authorId] = v;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5)); // 模拟复制滞后
            if (_latest.TryRemove(authorId, out var val)) _data[authorId] = val;
        });
    }
}
