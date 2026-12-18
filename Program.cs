// BurgerFlow.Api — API-слой между веб-витриной и базой (ПР7). Выполнил: Михель Павел, группа ПО-43
// Браузер не ходит в Postgres: он шлёт HTTP-запросы сюда, а API проверяет JWT Supabase и обращается
// к базе «от имени пользователя» (SET LOCAL ROLE web_client + request.jwt.claims), чтобы работал RLS.
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// --- Порт. Railway сообщает порт через переменную PORT, слушаем все адреса 0.0.0.0 ---
var port = Environment.GetEnvironmentVariable("PORT");
if (port != null) builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// --- Настройки (переменные окружения / user-secrets, в репозитории их нет) ---
var supabaseUrl = (builder.Configuration["Supabase:Url"]
    ?? throw new Exception("Не задан Supabase:Url")).TrimEnd('/');
var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new Exception("Не задана строка подключения Default");
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));

// --- CORS: каким сайтам разрешено обращаться к API (адрес символ в символ, без слэша в конце) ---
var origins = (builder.Configuration["Cors:Origins"] ?? "http://localhost:3000")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(o => o.AddPolicy("web", p =>
    p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));

// --- Проверка JWT: подпись проверяем публичными ключами Supabase (JWKS) ---
JsonWebKeySet? jwks = null;
var jwksLoadedAt = DateTime.MinValue;
var jwksLock = new object();
var jwksHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
IEnumerable<SecurityKey> GetSigningKeys(string? kid)
{
    lock (jwksLock)
    {
        var stale = DateTime.UtcNow - jwksLoadedAt > TimeSpan.FromMinutes(10);
        var unknownKey = kid != null && jwks != null && !jwks.Keys.Any(k => k.Kid == kid);
        if (jwks == null || stale || unknownKey)
        {
            var json = jwksHttp.GetStringAsync($"{supabaseUrl}/auth/v1/.well-known/jwks.json")
                               .GetAwaiter().GetResult();
            jwks = new JsonWebKeySet(json);
            jwksLoadedAt = DateTime.UtcNow;
        }
        return jwks.GetSigningKeys();
    }
}

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false; // чтобы claim "sub" остался с именем "sub"
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = $"{supabaseUrl}/auth/v1",
            ValidateAudience = true,
            ValidAudience = "authenticated",
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeyResolver = (token, securityToken, kid, parameters) => GetSigningKeys(kid)
        };
    });
builder.Services.AddAuthorization();

// --- Челлендж «защита от подбора»: ограничение частоты запросов по IP (ответ 429) ---
static string ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Общий лимит на любой запрос: 120 в минуту с одного адреса
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
    // Оформление заказов: не больше 10 за 10 секунд с одного адреса
    o.AddPolicy("orders", ctx =>
        RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10, Window = TimeSpan.FromSeconds(10), QueueLimit = 0
        }));
});

// Railway ставит API за прокси: настоящий IP клиента приходит в X-Forwarded-For
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

// Порядок важен: сначала CORS, потом проверка пропуска
app.UseForwardedHeaders();
app.UseCors("web");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// --- Выполнить работу с БД «от имени пользователя» ---
static async Task<T> AsUser<T>(AppDbContext db, ClaimsPrincipal user, Func<Task<T>> work)
{
    var sub = user.FindFirst("sub")?.Value
        ?? throw new UnauthorizedAccessException("В токене нет идентификатора пользователя");
    var claims = JsonSerializer.Serialize(new { sub, role = "authenticated" });

    await using var tx = await db.Database.BeginTransactionAsync();
    // 1. Сообщаем базе содержимое «пропуска» — отсюда auth.uid() узнаёт, кто это
    await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT set_config('request.jwt.claims', {claims}, true)");
    // 2. Просим базу «надеть бейдж веб-клиента»: теперь работают правила RLS.
    //    LOCAL — только до конца транзакции, соединение вернётся в пул чистым.
    await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE web_client");
    var result = await work();
    await tx.CommitAsync();
    return result;
}

static bool IsRlsDenied(Exception ex) =>
    ex is PostgresException { SqlState: "42501" } || ex.InnerException is PostgresException { SqlState: "42501" };

// --- Эндпоинты ---
app.MapGet("/", () => "BurgerFlow API работает");

// Меню публично: его может видеть любой, поэтому вход не нужен (читаем от имени API)
app.MapGet("/menu", async (AppDbContext db) =>
    await db.Dishes.AsNoTracking()
        .Where(d => d.IsAvailable)
        .OrderBy(d => d.CategoryId).ThenBy(d => d.Name)
        .Select(d => new { d.Id, d.Name, d.Price, Category = d.Category!.Name })
        .ToListAsync());

app.MapGet("/me", (ClaimsPrincipal user) => new
{
    id = user.FindFirst("sub")?.Value,
    email = user.FindFirst("email")?.Value
}).RequireAuthorization();

// Обрати внимание: здесь НЕТ Where по пользователю. Отбирает заказы сама база (RLS).
app.MapGet("/orders/my", async (ClaimsPrincipal user, AppDbContext db) =>
{
    var orders = await AsUser(db, user, () =>
        db.Orders.AsNoTracking()
            .OrderByDescending(o => o.CreatedAt)
            .Take(50)
            .Select(o => new
            {
                o.Id,
                o.CreatedAt,
                Total = o.TotalAmount,
                Last = o.StatusHistory
                    .OrderByDescending(h => h.ChangedAt)
                    .Select(h => new { h.Status!.Name, h.Status.Code })
                    .FirstOrDefault(),
                Items = o.Items.Select(i => new { i.DishId, i.Quantity, i.PriceAtOrder }).ToList()
            })
            .ToListAsync());

    // Названия блюд — публичные данные меню; web_client таблицу Dishes не видит, берём от имени API
    var dishIds = orders.SelectMany(o => o.Items).Select(i => i.DishId).Distinct().ToList();
    var names = await db.Dishes.AsNoTracking().Where(d => dishIds.Contains(d.Id))
        .ToDictionaryAsync(d => d.Id, d => d.Name);

    return Results.Ok(orders.Select(o => new
    {
        o.Id,
        o.CreatedAt,
        o.Total,
        Status = o.Last?.Name,
        StatusCode = o.Last?.Code,
        Items = o.Items.Select(i => new
        {
            Name = names.GetValueOrDefault(i.DishId, $"Блюдо #{i.DishId}"),
            i.Quantity,
            Price = i.PriceAtOrder
        })
    }));
}).RequireAuthorization();

app.MapPost("/orders", async (NewOrder dto, ClaimsPrincipal user, AppDbContext db, ILogger<Program> log) =>
{
    if (dto.Items == null || dto.Items.Count == 0 || dto.Items.Any(i => i.Quantity < 1 || i.Quantity > 50))
        return Results.BadRequest("Корзина пуста или указано неверное количество");

    var userId = Guid.Parse(user.FindFirst("sub")!.Value);

    // Цены берём из базы, а не из запроса: браузеру в этом доверять нельзя
    var ids = dto.Items.Select(i => i.DishId).Distinct().ToList();
    var dishes = await db.Dishes.AsNoTracking()
        .Where(d => d.IsAvailable && ids.Contains(d.Id))
        .ToDictionaryAsync(d => d.Id);
    if (dishes.Count != ids.Count)
        return Results.BadRequest("Какого-то из блюд нет в меню");

    // Клиент в нашей базе: при первом заказе создаём запись в Customers (доверенное действие API)
    var customer = await db.Customers.FirstOrDefaultAsync(c => c.UserId == userId);
    if (customer == null)
    {
        var cityId = await db.Cities.Where(c => c.IsActive)
            .OrderBy(c => c.Id).Select(c => c.Id).FirstAsync();
        customer = new Customer
        {
            Name = user.FindFirst("email")?.Value ?? "Клиент сайта",
            CityId = cityId,
            UserId = userId
        };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
    }

    // ДЕМО шага 10.4 (по умолчанию выключено!): DEMO_FOREIGN_CUSTOMER=1 подставляет в заказ ЧУЖОГО клиента,
    // имитируя ошибку программиста. База должна отказать (WITH CHECK web_orders_insert_own → 42501 → 403).
    var customerId = customer.Id;
    if (Environment.GetEnvironmentVariable("DEMO_FOREIGN_CUSTOMER") == "1")
        customerId = await db.Customers.Where(c => c.UserId != userId || c.UserId == null)
            .OrderBy(c => c.Id).Select(c => c.Id).FirstAsync(); // ВРЕМЕННО, для эксперимента

    // Начальный статус «Создан» (ПР5)
    var createdStatusId = await db.OrderStatuses
        .Where(s => s.Code == "created").Select(s => s.Id).FirstAsync();

    var order = new Order
    {
        CustomerId = customerId,
        CreatedAt = DateTime.UtcNow,
        Items = dto.Items.Select(i => new OrderItem
        {
            DishId = i.DishId,
            Quantity = i.Quantity,
            PriceAtOrder = dishes[i.DishId].Price
        }).ToList(),
        StatusHistory = new List<OrderStatusHistory>
        {
            new() { StatusId = createdStatusId, ChangedAt = DateTime.UtcNow, Comment = "Заказ оформлен на сайте" }
        }
    };
    order.TotalAmount = order.Items.Sum(i => i.PriceAtOrder * i.Quantity);

    try
    {
        // Заказ, позиции и статус — одним SaveChanges, атомарно, от имени пользователя
        await AsUser(db, user, async () =>
        {
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            return true;
        });
    }
    catch (Exception ex) when (IsRlsDenied(ex))
    {
        var pg = ex as PostgresException ?? (PostgresException)ex.InnerException!;
        log.LogWarning("База отказала (RLS): {Code} {Message}", pg.SqlState, pg.MessageText);
        return Results.Problem(statusCode: 403, title: "База отказала (RLS)", detail: $"{pg.SqlState}: {pg.MessageText}");
    }

    return Results.Created($"/orders/{order.Id}", new { order.Id, Total = order.TotalAmount });
}).RequireAuthorization().RequireRateLimiting("orders");

app.Run();
