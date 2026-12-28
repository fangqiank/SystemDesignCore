using Microsoft.EntityFrameworkCore;

// ============================================================
// 概念②：数据建模 — 关系型 + 规范化
// ------------------------------------------------------------
// 规范化：Author 独立表，Post 只存 AuthorId；
// 作者改名只改一行，读时 join —— 而不是把作者名复制进每条帖子。
// demo 用 SQLite；生产默认 Postgres（功能最全的关系型）。
// ============================================================
class Author
{
    public int Id { get; set; }
    public string Email { get; set; } = default!;
    public string DisplayName { get; set; } = default!;
    public string UserId { get; set; } = default!; // JWT 里的 sub，SSE 通知按它路由
    public bool IsPrivate { get; set; } // CAP 演示：主库立即生效，副本延迟同步
}

class Post
{
    public long Id { get; set; }
    public int AuthorId { get; set; }
    public Author Author { get; set; } = default!;
    public string Caption { get; set; } = default!;
    public DateTime CreatedAt { get; set; }
    public int LikeCount { get; set; }
}

class Like
{
    public long Id { get; set; }
    public long PostId { get; set; }
    public string UserId { get; set; } = default!;
    public DateTime CreatedAt { get; set; }
}

class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Author> Authors => Set<Author>();
    public DbSet<Post> Posts => Set<Post>();
    public DbSet<Like> Likes => Set<Like>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // 概念④「索引」：索引是让查询在十亿行里毫秒级返回的前提，按读路径建索引
        // 登录按 email 查用户 → 唯一索引
        b.Entity<Author>().HasIndex(a => a.Email).IsUnique();

        // feed 游标分页按时间倒序 → 时间索引（B-tree，支持精确匹配 + 范围查询）
        b.Entity<Post>().HasIndex(p => p.CreatedAt);

        // 个人主页「某人的帖子按时间翻页」→ 复合索引 (AuthorId, CreatedAt DESC)
        b.Entity<Post>().HasIndex(p => new { p.AuthorId, p.CreatedAt }).IsDescending(false, true);

        // 每人每帖只能点赞一次 → 数据库约束兜底，不靠应用层检查
        b.Entity<Like>().HasIndex(l => new { l.PostId, l.UserId }).IsUnique();
    }
}

// ---- API 返回结构 ----
record FeedItem(long Id, long AuthorId, string Caption, string Author, DateTime CreatedAt, int LikeCount);
record FeedPage(List<FeedItem> Items, string? NextCursor);
record Notification(string From, long PostId, string Caption, DateTime At);
