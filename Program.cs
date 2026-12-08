using System.Data;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
var configuredUrls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
var port = Environment.GetEnvironmentVariable("PORT");
var defaultUrl = int.TryParse(port, out var portNumber) && portNumber is > 0 and <= 65535
    ? $"http://0.0.0.0:{portNumber}"
    : "http://localhost:5080";
builder.WebHost.UseUrls(string.IsNullOrWhiteSpace(configuredUrls) ? defaultUrl : configuredUrls);
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
});
var rootPath = builder.Environment.ContentRootPath;
var configuredStoragePath = Environment.GetEnvironmentVariable("SOLSTICE_DATA_DIR");
var storagePath = string.IsNullOrWhiteSpace(configuredStoragePath) ? rootPath : Path.GetFullPath(configuredStoragePath);
var dataDirectory = Path.Combine(storagePath, "data");
var uploadDirectory = Path.Combine(storagePath, "uploads");
var databasePath = Path.Combine(dataDirectory, "solstice.db");
Directory.CreateDirectory(dataDirectory);
Directory.CreateDirectory(uploadDirectory);
Db.ConnectionString = new SqliteConnectionStringBuilder
{
    DataSource = databasePath,
    ForeignKeys = true,
    Pooling = true
}.ToString();

Db.Initialize(Path.Combine(rootPath, "database.sql"));
builder.Services.AddHostedService<PayMongoExpiryWorker>();
builder.Services.AddHostedService<XenditExpiryWorker>();
var app = builder.Build();
app.UseForwardedHeaders();

app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "/";
    if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
        path.Equals("/api", StringComparison.OrdinalIgnoreCase))
    {
        await next();
        return;
    }

    var allowed = path.Equals("/", StringComparison.Ordinal) ||
        new[] { "index.html", "Product.html", "Login.html", "cart.html", "demo-checkout.html", "artist.html", "collector.html", "artist-dashboard.html", "collector-dashboard.html" }
            .Any(name => path.Equals("/" + name, StringComparison.OrdinalIgnoreCase)) ||
        path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/css/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/js/", StringComparison.OrdinalIgnoreCase);
    if (!allowed)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});

var contentTypeProvider = new FileExtensionContentTypeProvider();
app.UseDefaultFiles(new DefaultFilesOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(rootPath)
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(rootPath),
    ContentTypeProvider = contentTypeProvider,
    ServeUnknownFileTypes = false
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(uploadDirectory),
    RequestPath = "/uploads",
    ContentTypeProvider = contentTypeProvider,
    ServeUnknownFileTypes = false
});

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", database = "sqlite" }));
app.MapGet("/api/payments/config", () =>
{
    var demo = PaymentSettings.IsDemoMode;
    var provider = PaymentSettings.Provider;
    var configured = demo ||
        (provider == "xendit" && Xendit.GetSecretKey() is not null) ||
        (provider == "paymongo" && PayMongo.GetSecretKey() is not null);
    return Results.Ok(new
    {
        provider,
        mode = provider == "xendit" ? Xendit.Mode : provider == "paymongo" ? PayMongo.Mode : "demo",
        demo,
        test = provider == "xendit" ? Xendit.IsTestMode : provider == "paymongo" && !PayMongo.IsLiveMode,
        configured
    });
});

app.MapPost("/api/auth/register", (RegisterRequest request) =>
{
    var name = request.Name?.Trim();
    var email = request.Email?.Trim().ToLowerInvariant();
    var role = request.Role?.Trim().ToLowerInvariant();
    var password = request.Password;
    if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
        return Results.BadRequest(new { error = "Enter a name between 1 and 100 characters." });
    if (!ValidEmail(email))
        return Results.BadRequest(new { error = "Enter a valid email address." });
    if (role is not ("artist" or "collector"))
        return Results.BadRequest(new { error = "Choose artist or collector account type." });
    if (password is null || password.Length < 12 || password.Length > 256)
        return Results.BadRequest(new { error = "Password must be between 12 and 256 characters." });

    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO users (role, name, email, password_hash, bio, location)
        VALUES ($role, $name, $email, $password, '', '')
        """;
    command.Parameters.AddWithValue("$role", role);
    command.Parameters.AddWithValue("$name", name);
    command.Parameters.AddWithValue("$email", email!);
    command.Parameters.AddWithValue("$password", Passwords.Hash(password));
    try
    {
        command.ExecuteNonQuery();
    }
    catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
    {
        return Results.Conflict(new { error = "An account with that email already exists." });
    }

    var userId = Db.LastInsertId(connection);
    return IssueSession(connection, userId);
});

app.MapPost("/api/auth/login", (LoginRequest request) =>
{
    var email = request.Email?.Trim().ToLowerInvariant();
    if (!ValidEmail(email) || string.IsNullOrEmpty(request.Password))
        return Results.BadRequest(new { error = "Email and password are required." });

    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, role, name, email, password_hash, avatar_url, bio, location
        FROM users WHERE email = $email AND is_demo = 0
        """;
    command.Parameters.AddWithValue("$email", email!);
    using var reader = command.ExecuteReader();
    if (!reader.Read() || !Passwords.Verify(request.Password, reader.IsDBNull(4) ? null : reader.GetString(4)))
        return Results.Json(new { error = "Email or password is incorrect." }, statusCode: StatusCodes.Status401Unauthorized);
    var userId = reader.GetInt32(0);
    var role = reader.GetString(1);
    var user = new User(userId, role, reader.GetString(2), reader.GetString(3),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? "" : reader.GetString(6),
        reader.IsDBNull(7) ? "" : reader.GetString(7));
    reader.Close();
    if (!string.IsNullOrWhiteSpace(request.Role) && !role.Equals(request.Role, StringComparison.OrdinalIgnoreCase))
        return Results.Json(new { error = "This account does not have the selected account type." }, statusCode: StatusCodes.Status403Forbidden);
    return IssueSession(connection, userId, user);
});

app.MapGet("/api/auth/me", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    return user is null ? Unauthorized() : Results.Ok(user);
});

app.MapPost("/api/auth/logout", (HttpContext context) =>
{
    var token = Db.BearerToken(context);
    if (token is null) return Unauthorized();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "DELETE FROM sessions WHERE token_hash = $token";
    command.Parameters.AddWithValue("$token", Db.HashToken(token));
    command.ExecuteNonQuery();
    return Results.Ok(new { message = "Signed out." });
});

app.MapGet("/api/artworks", (string? search, string? category, int? artistId, string? sort) =>
{
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    var sql = """
        SELECT a.id, a.title, a.category, a.medium, a.description, a.price, a.image_url,
               a.edition_size, a.stock, a.status, a.artist_id, u.name AS artist_name,
               u.avatar_url AS artist_avatar
        FROM artworks a JOIN users u ON u.id = a.artist_id
        WHERE a.status = 'published'
        """;
    if (!string.IsNullOrWhiteSpace(search))
    {
        sql += " AND (a.title LIKE $search OR a.description LIKE $search OR a.category LIKE $search OR u.name LIKE $search)";
        command.Parameters.AddWithValue("$search", "%" + search.Trim() + "%");
    }
    if (!string.IsNullOrWhiteSpace(category))
    {
        sql += " AND lower(a.category) = lower($category)";
        command.Parameters.AddWithValue("$category", category.Trim());
    }
    if (artistId is > 0)
    {
        sql += " AND a.artist_id = $artist";
        command.Parameters.AddWithValue("$artist", artistId.Value);
    }
    sql += sort?.ToLowerInvariant() switch
    {
        "price-asc" => " ORDER BY a.price ASC",
        "price-desc" => " ORDER BY a.price DESC",
        "newest" => " ORDER BY a.created_at DESC",
        _ => " ORDER BY a.is_featured DESC, a.id ASC"
    };
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var items = new List<object>();
    while (reader.Read()) items.Add(Db.ArtworkObject(reader));
    return Results.Ok(items);
});

app.MapGet("/api/artworks/{id:int}", (int id) =>
{
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT a.id, a.title, a.category, a.medium, a.description, a.price, a.image_url,
               a.edition_size, a.stock, a.status, a.artist_id, u.name AS artist_name,
               u.avatar_url AS artist_avatar, u.bio AS artist_bio, u.location AS artist_location
        FROM artworks a JOIN users u ON u.id = a.artist_id
        WHERE a.id = $id AND a.status = 'published'
        """;
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    return reader.Read() ? Results.Ok(Db.ArtworkObject(reader, true)) : Results.NotFound(new { error = "Artwork not found." });
});

app.MapGet("/api/artists", () =>
{
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT u.id, u.name, u.avatar_url, u.bio, u.location,
               COUNT(a.id) AS artwork_count
        FROM users u LEFT JOIN artworks a ON a.artist_id = u.id AND a.status = 'published'
        WHERE u.role = 'artist'
        GROUP BY u.id ORDER BY u.is_demo DESC, u.name
        """;
    using var reader = command.ExecuteReader();
    var artists = new List<object>();
    while (reader.Read())
        artists.Add(new { id = reader.GetInt32(0), name = reader.GetString(1), avatarUrl = Db.NullableString(reader, 2), bio = Db.NullableString(reader, 3), location = Db.NullableString(reader, 4), artworkCount = reader.GetInt32(5) });
    return Results.Ok(artists);
});

app.MapGet("/api/artists/{id:int}", (int id) =>
{
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, name, avatar_url, bio, location, created_at FROM users WHERE id = $id AND role = 'artist'";
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    if (!reader.Read()) return Results.NotFound(new { error = "Artist not found." });
    var artist = new { id = reader.GetInt32(0), name = reader.GetString(1), avatarUrl = Db.NullableString(reader, 2), bio = Db.NullableString(reader, 3), location = Db.NullableString(reader, 4), createdAt = reader.GetString(5) };
    reader.Close();
    var followerCount = Db.ScalarInt(connection, "SELECT COUNT(*) FROM artist_follows WHERE artist_id=$id", ("$id", id));
    var soldCount = Db.ScalarInt(connection, """
        SELECT COALESCE(SUM(oi.quantity),0)
        FROM order_items oi JOIN orders o ON o.id=oi.order_id
        JOIN artworks a ON a.id=oi.artwork_id
        WHERE a.artist_id=$id AND o.payment_status='paid'
          AND NOT EXISTS (SELECT 1 FROM payment_transactions p WHERE p.order_id=o.id AND (p.is_demo=1 OR p.is_test=1))
        """, ("$id", id));
    using var worksCommand = connection.CreateCommand();
    worksCommand.CommandText = """
        SELECT a.id, a.title, a.category, a.medium, a.description, a.price, a.image_url,
               a.edition_size, a.stock, a.status, a.artist_id, u.name AS artist_name, u.avatar_url AS artist_avatar
        FROM artworks a JOIN users u ON u.id = a.artist_id
        WHERE a.artist_id = $id AND a.status = 'published' ORDER BY a.created_at DESC
        """;
    worksCommand.Parameters.AddWithValue("$id", id);
    using var worksReader = worksCommand.ExecuteReader();
    var works = new List<object>();
    while (worksReader.Read()) works.Add(Db.ArtworkObject(worksReader));
    return Results.Ok(new { artist, artworks = works, followerCount, soldCount });
});

app.MapPost("/api/collector/saved/{artworkId:int}", (HttpContext context, int artworkId) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT OR IGNORE INTO saved_artworks (collector_id, artwork_id)
        SELECT $collector, id FROM artworks WHERE id = $artwork AND status = 'published'
        """;
    command.Parameters.AddWithValue("$collector", user.Id);
    command.Parameters.AddWithValue("$artwork", artworkId);
    if (command.ExecuteNonQuery() == 0) return Results.NotFound(new { error = "Artwork not found." });
    return Results.Ok(new { saved = true, artworkId });
});

app.MapDelete("/api/collector/saved/{artworkId:int}", (HttpContext context, int artworkId) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "DELETE FROM saved_artworks WHERE collector_id = $collector AND artwork_id = $artwork";
    command.Parameters.AddWithValue("$collector", user.Id);
    command.Parameters.AddWithValue("$artwork", artworkId);
    command.ExecuteNonQuery();
    return Results.Ok(new { saved = false, artworkId });
});

app.MapGet("/api/collector/saved", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = Db.ArtworkSelect + " JOIN saved_artworks s ON s.artwork_id = a.id WHERE s.collector_id = $collector ORDER BY s.saved_at DESC";
    command.Parameters.AddWithValue("$collector", user.Id);
    using var reader = command.ExecuteReader();
    var works = new List<object>();
    while (reader.Read()) works.Add(Db.ArtworkObject(reader));
    return Results.Ok(works);
});

app.MapGet("/api/collector/following", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT u.id, u.name, u.avatar_url, u.bio, u.location
        FROM artist_follows f JOIN users u ON u.id = f.artist_id
        WHERE f.collector_id = $collector ORDER BY f.followed_at DESC
        """;
    command.Parameters.AddWithValue("$collector", user.Id);
    using var reader = command.ExecuteReader();
    var artists = new List<object>();
    while (reader.Read()) artists.Add(new { id = reader.GetInt32(0), name = reader.GetString(1), avatarUrl = Db.NullableString(reader, 2), bio = Db.NullableString(reader, 3), location = Db.NullableString(reader, 4) });
    return Results.Ok(artists);
});

app.MapPost("/api/collector/following/{artistId:int}", (HttpContext context, int artistId) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "INSERT OR IGNORE INTO artist_follows (collector_id, artist_id) SELECT $collector, id FROM users WHERE id = $artist AND role = 'artist'";
    command.Parameters.AddWithValue("$collector", user.Id);
    command.Parameters.AddWithValue("$artist", artistId);
    if (command.ExecuteNonQuery() == 0) return Results.NotFound(new { error = "Artist not found." });
    return Results.Ok(new { following = true, artistId });
});

app.MapDelete("/api/collector/following/{artistId:int}", (HttpContext context, int artistId) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "DELETE FROM artist_follows WHERE collector_id = $collector AND artist_id = $artist";
    command.Parameters.AddWithValue("$collector", user.Id);
    command.Parameters.AddWithValue("$artist", artistId);
    command.ExecuteNonQuery();
    return Results.Ok(new { following = false, artistId });
});

app.MapGet("/api/cart", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.id, c.artwork_id, a.title, a.price, a.image_url, c.quantity, c.print_size,
               a.stock, a.artist_id, u.name
        FROM cart_items c JOIN artworks a ON a.id = c.artwork_id
        JOIN users u ON u.id = a.artist_id
        WHERE c.collector_id = $collector ORDER BY c.added_at DESC
        """;
    command.Parameters.AddWithValue("$collector", user.Id);
    using var reader = command.ExecuteReader();
    var items = new List<object>();
    var subtotal = 0d;
    while (reader.Read())
    {
        var item = new { id = reader.GetInt32(0), artworkId = reader.GetInt32(1), title = reader.GetString(2), price = reader.GetDouble(3), imageUrl = reader.GetString(4), quantity = reader.GetInt32(5), printSize = reader.GetString(6), stock = reader.GetInt32(7), artistId = reader.GetInt32(8), artistName = reader.GetString(9) };
        items.Add(item);
        subtotal += item.price * item.quantity;
    }
    return Results.Ok(new { items, subtotal, shipping = 0, total = subtotal });
});

app.MapPost("/api/cart", (HttpContext context, CartItemRequest request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    if (request.ArtworkId < 1 || request.Quantity is < 1 or > 20 || string.IsNullOrWhiteSpace(request.PrintSize) || request.PrintSize.Length > 60)
        return Results.BadRequest(new { error = "Artwork, print size, and a quantity from 1 to 20 are required." });
    using var connection = Db.Open();
    using var check = connection.CreateCommand();
    check.CommandText = "SELECT stock, status FROM artworks WHERE id = $id";
    check.Parameters.AddWithValue("$id", request.ArtworkId);
    using var reader = check.ExecuteReader();
    if (!reader.Read() || reader.GetString(1) != "published") return Results.NotFound(new { error = "Artwork is unavailable." });
    var stock = reader.GetInt32(0);
    reader.Close();
    using var currentQuantity = connection.CreateCommand();
    currentQuantity.CommandText = "SELECT COALESCE(SUM(quantity), 0) FROM cart_items WHERE collector_id=$collector AND artwork_id=$artwork";
    currentQuantity.Parameters.AddWithValue("$collector", user.Id);
    currentQuantity.Parameters.AddWithValue("$artwork", request.ArtworkId);
    if (Convert.ToInt32(currentQuantity.ExecuteScalar()) + request.Quantity > stock)
        return Results.Conflict(new { error = "Requested quantity exceeds available stock." });
    using var insert = connection.CreateCommand();
    insert.CommandText = """
        INSERT INTO cart_items (collector_id, artwork_id, quantity, print_size)
        VALUES ($collector, $artwork, $quantity, $size)
        ON CONFLICT (collector_id, artwork_id, print_size)
        DO UPDATE SET quantity = cart_items.quantity + excluded.quantity
        """;
    insert.Parameters.AddWithValue("$collector", user.Id);
    insert.Parameters.AddWithValue("$artwork", request.ArtworkId);
    insert.Parameters.AddWithValue("$quantity", request.Quantity);
    insert.Parameters.AddWithValue("$size", request.PrintSize.Trim());
    insert.ExecuteNonQuery();
    return Results.Ok(new { added = true });
});

app.MapPut("/api/cart/{id:int}", (HttpContext context, int id, CartQuantityRequest request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    if (request.Quantity is < 1 or > 20) return Results.BadRequest(new { error = "Quantity must be between 1 and 20." });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        UPDATE cart_items SET quantity = $quantity
        WHERE id = $id AND collector_id = $collector
          AND $quantity <= (SELECT stock FROM artworks WHERE id = cart_items.artwork_id)
        """;
    command.Parameters.AddWithValue("$quantity", request.Quantity);
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$collector", user.Id);
    if (command.ExecuteNonQuery() == 0) return Results.Conflict(new { error = "Cart item was not found or exceeds available stock." });
    return Results.Ok(new { updated = true });
});

app.MapDelete("/api/cart/{id:int}", (HttpContext context, int id) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "DELETE FROM cart_items WHERE id = $id AND collector_id = $collector";
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$collector", user.Id);
    command.ExecuteNonQuery();
    return Results.Ok(new { removed = true });
});

app.MapPost("/api/orders", async (HttpContext context, CheckoutRequest request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    if (string.IsNullOrWhiteSpace(request.ShippingName) || string.IsNullOrWhiteSpace(request.Address) ||
        string.IsNullOrWhiteSpace(request.City) || string.IsNullOrWhiteSpace(request.PostalCode))
        return Results.BadRequest(new { error = "Complete all shipping details before placing your order." });
    if (request.PaymentMethod is not ("card" or "gcash"))
        return Results.BadRequest(new { error = "Choose card or GCash to continue to secure checkout." });
    if (request.ShippingName.Length > 100 || request.Address.Length > 200 || request.City.Length > 100 || request.PostalCode.Length > 20)
        return Results.BadRequest(new { error = "Shipping details exceed the allowed length." });

    var provider = PaymentSettings.Provider;
    if (provider is not ("demo" or "xendit" or "paymongo"))
        return Results.Json(new { error = "The configured payment provider is not supported." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    var isDemoMode = provider == "demo";
    var isTestMode = provider == "xendit" ? Xendit.IsTestMode : provider == "paymongo" && !PayMongo.IsLiveMode;
    var secretKey = provider switch
    {
        "xendit" => Xendit.GetSecretKey(),
        "paymongo" => PayMongo.GetSecretKey(),
        _ => null
    };
    if (!isDemoMode && secretKey is null)
        return Results.Json(new { error = provider == "xendit"
            ? "Xendit credentials are not configured for the selected mode. Set XENDIT_MODE and XENDIT_SECRET_KEY on the server."
            : "PayMongo is not configured. Set PAYMONGO_MODE and PAYMONGO_SECRET_KEY on the server." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    Uri? publicUri = null;
    if (!isDemoMode)
    {
        var publicBaseUrl = provider == "xendit"
            ? Environment.GetEnvironmentVariable("XENDIT_PUBLIC_BASE_URL")?.TrimEnd('/')
            : Environment.GetEnvironmentVariable("PAYMONGO_PUBLIC_BASE_URL")?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(publicBaseUrl) &&
            provider == "xendit" && Xendit.IsTestMode &&
            context.Request.IsHttps && context.Request.Host.HasValue &&
            !IsLoopbackHost(context.Request.Host.Host))
        {
            publicBaseUrl = $"https://{context.Request.Host.Value}";
        }
        var allowHttpLocalhost = provider == "xendit" && (Xendit.IsTestMode || Xendit.Mode == "test");
        if (!Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out publicUri) ||
            (provider == "xendit" && !allowHttpLocalhost && publicUri.Scheme != Uri.UriSchemeHttps) ||
            (provider == "paymongo" && PayMongo.IsLiveMode && publicUri.Scheme != Uri.UriSchemeHttps))
            return Results.Json(new { error = provider == "xendit"
                ? "Configure XENDIT_PUBLIC_BASE_URL with the app's public HTTPS URL (for example, your Cloudflare Tunnel URL)."
                : "Configure PAYMONGO_PUBLIC_BASE_URL with the app's public HTTPS address." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var reference = "SAH-" + Guid.NewGuid().ToString("N");
    using var connection = Db.Open();
    using var itemsCommand = connection.CreateCommand();
    itemsCommand.CommandText = """
        SELECT c.artwork_id, c.quantity, c.print_size, a.price, a.stock, a.status, a.title
        FROM cart_items c JOIN artworks a ON a.id = c.artwork_id
        WHERE c.collector_id = $collector
        """;
    itemsCommand.Parameters.AddWithValue("$collector", user.Id);
    var items = new List<(int ArtworkId, int Quantity, string Size, double Price, int Stock, string Title)>();
    using (var reader = itemsCommand.ExecuteReader())
    {
        while (reader.Read())
        {
            if (reader.GetString(5) != "published" || reader.GetInt32(1) > reader.GetInt32(4))
                return Results.Conflict(new { error = "An item in your cart is no longer available in the requested quantity." });
            var size = reader.GetString(2);
            if (!CommissionPolicy.IsSupportedSize(size))
                return Results.Conflict(new { error = "An item in your cart has an unsupported print size. Remove it and add it again." });
            items.Add((reader.GetInt32(0), reader.GetInt32(1), size, reader.GetDouble(3), reader.GetInt32(4), reader.GetString(6)));
        }
    }
    if (items.Count == 0) return Results.BadRequest(new { error = "Your cart is empty." });
    var subtotalCents = items.Sum(item => decimal.ToInt64(decimal.Round((decimal)item.Price * 100m, 0, MidpointRounding.AwayFromZero)) * item.Quantity);
    var subtotal = subtotalCents / 100d;
    if (subtotal <= 0 || subtotal > 1_000_000)
        return Results.BadRequest(new { error = "The order total is outside the supported payment range." });
    var checkoutLines = items.Select(item => new PayMongoLineItem(
        $"{item.Title} ({item.Size})",
        decimal.ToInt64(decimal.Round((decimal)item.Price * 100m, 0, MidpointRounding.AwayFromZero)),
        item.Quantity)).ToArray();
    string? paymentSessionId = null;
    var checkoutUrl = $"/demo-checkout.html?reference={Uri.EscapeDataString(reference)}";
    if (!isDemoMode)
    {
        try
        {
            var successUrl = new Uri(publicUri!, $"/cart.html?xendit=success&reference={Uri.EscapeDataString(reference)}").ToString();
            var cancelUrl = new Uri(publicUri!, $"/cart.html?xendit=cancel&reference={Uri.EscapeDataString(reference)}").ToString();
            if (provider == "xendit")
            {
                var session = await Xendit.CreatePaymentSessionAsync(
                    secretKey!, request.PaymentMethod, reference, subtotalCents, request.ShippingName.Trim(),
                    user.Email, successUrl, cancelUrl, context.RequestAborted);
                paymentSessionId = session.SessionId;
                checkoutUrl = session.CheckoutUrl;
            }
            else
            {
                var checkout = await PayMongo.CreateCheckoutSessionAsync(
                    secretKey!, request.PaymentMethod, reference, checkoutLines,
                    new Uri(publicUri!, $"/cart.html?paymongo=success&reference={Uri.EscapeDataString(reference)}").ToString(),
                    new Uri(publicUri!, $"/cart.html?paymongo=cancel&reference={Uri.EscapeDataString(reference)}").ToString(),
                    context.RequestAborted);
                paymentSessionId = checkout.SessionId;
                checkoutUrl = checkout.CheckoutUrl;
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            app.Logger.LogError(exception, "Could not create {Provider} checkout session for {Reference}.", provider, reference);
            return Results.Json(new { error = "Could not start secure checkout. Please try again." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    using var transaction = connection.BeginTransaction();
    var confirmedCart = new List<(int ArtworkId, int Quantity, string Size, double Price, int Stock, string Title)>();
    using (var verifyCart = connection.CreateCommand())
    {
        verifyCart.Transaction = transaction;
        verifyCart.CommandText = """
            SELECT c.artwork_id, c.quantity, c.print_size, a.price, a.stock, a.status, a.title
            FROM cart_items c JOIN artworks a ON a.id = c.artwork_id
            WHERE c.collector_id = $collector ORDER BY c.artwork_id, c.print_size
            """;
        verifyCart.Parameters.AddWithValue("$collector", user.Id);
        using var reader = verifyCart.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(5) != "published" || reader.GetInt32(1) > reader.GetInt32(4))
                return Results.Conflict(new { error = "An item in your cart changed during checkout. Refresh your cart and try again." });
            confirmedCart.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2), reader.GetDouble(3), reader.GetInt32(4), reader.GetString(6)));
        }
    }
    if (confirmedCart.Count != items.Count || confirmedCart.OrderBy(i => i.ArtworkId).ThenBy(i => i.Size)
        .Zip(items.OrderBy(i => i.ArtworkId).ThenBy(i => i.Size))
        .Any(pair => pair.First.ArtworkId != pair.Second.ArtworkId || pair.First.Quantity != pair.Second.Quantity ||
                     pair.First.Size != pair.Second.Size || pair.First.Price != pair.Second.Price))
        return Results.Conflict(new { error = "Your cart changed during checkout. Refresh your cart and try again." });

    using var orderCommand = connection.CreateCommand();
    orderCommand.Transaction = transaction;
    orderCommand.CommandText = """
        INSERT INTO orders (collector_id, status, payment_status, payment_method, subtotal, shipping, total, shipping_name, shipping_address, shipping_city, shipping_postal_code)
        VALUES ($collector, 'pending', 'awaiting_payment', 'cash_on_delivery', $subtotal, 0, $subtotal, $name, $address, $city, $postal)
        """;
    orderCommand.Parameters.AddWithValue("$collector", user.Id);
    orderCommand.Parameters.AddWithValue("$subtotal", subtotal);
    orderCommand.Parameters.AddWithValue("$name", request.ShippingName.Trim());
    orderCommand.Parameters.AddWithValue("$address", request.Address.Trim());
    orderCommand.Parameters.AddWithValue("$city", request.City.Trim());
    orderCommand.Parameters.AddWithValue("$postal", request.PostalCode.Trim());
    orderCommand.ExecuteNonQuery();
    var orderId = Db.LastInsertId(connection);
    foreach (var item in items)
    {
        using var addItem = connection.CreateCommand();
        addItem.Transaction = transaction;
        addItem.CommandText = "INSERT INTO order_items (order_id, artwork_id, quantity, unit_price, print_size) VALUES ($order, $artwork, $quantity, $price, $size)";
        addItem.Parameters.AddWithValue("$order", orderId);
        addItem.Parameters.AddWithValue("$artwork", item.ArtworkId);
        addItem.Parameters.AddWithValue("$quantity", item.Quantity);
        addItem.Parameters.AddWithValue("$price", item.Price);
        addItem.Parameters.AddWithValue("$size", item.Size);
        addItem.ExecuteNonQuery();
        var orderItemId = Db.LastInsertId(connection);
        var grossCents = decimal.ToInt64(decimal.Round((decimal)item.Price * 100m, 0, MidpointRounding.AwayFromZero)) * item.Quantity;
        var commissionRate = CommissionPolicy.GetRateBasisPoints(item.Size, (decimal)item.Price);
        var commissionCents = decimal.ToInt64(decimal.Round(grossCents * commissionRate / 10_000m, 0, MidpointRounding.AwayFromZero));
        using var commission = connection.CreateCommand();
        commission.Transaction = transaction;
        commission.CommandText = """
            INSERT INTO order_item_commissions (order_item_id, gross_cents, commission_cents, artist_net_cents, rate_basis_points)
            VALUES ($item, $gross, $commission, $net, $rate)
            """;
        commission.Parameters.AddWithValue("$item", orderItemId);
        commission.Parameters.AddWithValue("$gross", grossCents);
        commission.Parameters.AddWithValue("$commission", commissionCents);
        commission.Parameters.AddWithValue("$net", grossCents - commissionCents);
        commission.Parameters.AddWithValue("$rate", commissionRate);
        commission.ExecuteNonQuery();
        if (!isDemoMode)
        {
            using var stock = connection.CreateCommand();
            stock.Transaction = transaction;
            stock.CommandText = "UPDATE artworks SET stock = stock - $quantity WHERE id = $artwork AND stock >= $quantity";
            stock.Parameters.AddWithValue("$quantity", item.Quantity);
            stock.Parameters.AddWithValue("$artwork", item.ArtworkId);
            if (stock.ExecuteNonQuery() != 1) return Results.Conflict(new { error = "Stock changed during checkout. Refresh your cart and try again." });
        }
    }
    using (var payment = connection.CreateCommand())
    {
        payment.Transaction = transaction;
        payment.CommandText = """
            INSERT INTO payment_transactions (order_id, provider, payment_method, reference_number, checkout_session_id, status, is_demo, is_test, stock_deducted)
            VALUES ($order, $provider, $method, $reference, $session, 'pending', $isDemo, $isTest, $stockDeducted)
            """;
        payment.Parameters.AddWithValue("$order", orderId);
        payment.Parameters.AddWithValue("$provider", provider);
        payment.Parameters.AddWithValue("$method", request.PaymentMethod);
        payment.Parameters.AddWithValue("$reference", reference);
        payment.Parameters.AddWithValue("$session", isDemoMode ? "demo_" + reference : paymentSessionId!);
        payment.Parameters.AddWithValue("$isDemo", isDemoMode ? 1 : 0);
        payment.Parameters.AddWithValue("$isTest", isTestMode ? 1 : 0);
        payment.Parameters.AddWithValue("$stockDeducted", isDemoMode ? 0 : 1);
        payment.ExecuteNonQuery();
    }
    using var clearCart = connection.CreateCommand();
    clearCart.Transaction = transaction;
    clearCart.CommandText = "DELETE FROM cart_items WHERE collector_id = $collector";
    clearCart.Parameters.AddWithValue("$collector", user.Id);
    clearCart.ExecuteNonQuery();
    transaction.Commit();
    return Results.Ok(new { id = orderId, reference, checkoutUrl, total = subtotal, status = "pending", paymentStatus = "awaiting_payment", demo = isDemoMode, test = isTestMode });
});

app.MapGet("/api/orders/payments/{reference}", async (HttpContext context, string reference) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT o.id,
               CASE WHEN p.status='expired' THEN 'cancelled'
                    WHEN p.is_demo=1 AND p.status='paid' THEN 'demo_paid'
                    WHEN p.is_demo=1 THEN 'demo_pending'
                    WHEN p.is_test=1 AND p.status='paid' THEN 'test_paid'
                    WHEN p.is_test=1 THEN 'test_pending'
                    ELSE o.payment_status END,
               o.status, p.checkout_session_id, p.is_demo, p.payment_method, p.status, p.provider, p.is_test
        FROM orders o JOIN payment_transactions p ON p.order_id=o.id
        WHERE o.collector_id=$collector AND p.reference_number=$reference
        """;
    command.Parameters.AddWithValue("$collector", user.Id);
    command.Parameters.AddWithValue("$reference", reference);
    using var reader = command.ExecuteReader();
    if (!reader.Read()) return Results.NotFound(new { error = "Payment order not found." });
    var orderId = reader.GetInt32(0);
    var paymentStatus = reader.GetString(1);
    var orderStatus = reader.GetString(2);
    var sessionId = reader.GetString(3);
    var isDemo = reader.GetInt32(4) == 1;
    var paymentMethod = reader.GetString(5);
    var transactionStatus = reader.GetString(6);
    var provider = reader.GetString(7);
    var isTest = reader.GetInt32(8) == 1;
    reader.Close();
    if (!isDemo && provider == "xendit" && transactionStatus == "pending" && orderStatus != "cancelled")
    {
        var secretKey = Xendit.GetSecretKey();
        if (secretKey is null) return Results.Json(new { error = "Xendit is not configured for test payments." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        try
        {
            var session = await Xendit.GetSessionAsync(secretKey, sessionId, context.RequestAborted);
            if (session.ReferenceId != reference)
                return Results.Conflict(new { error = "Xendit session reference did not match the order." });
            if (session.Status == "COMPLETED")
            {
                if (session.PaymentId is null)
                    return Results.Json(new { error = "Xendit completed the session without a payment ID." }, statusCode: StatusCodes.Status502BadGateway);
                var applied = PaymentSettlement.ApplyPaidPayment(connection, reference, sessionId,
                    session.PaymentId, session.AmountCents, 0, "xendit");
                if (!applied) return Results.Conflict(new { error = "Payment confirmation did not match the order total." });
                paymentStatus = isTest ? "test_paid" : "paid";
                orderStatus = "processing";
            }
            else if (session.Status is "EXPIRED" or "CANCELED")
            {
                if (!PaymentSettlement.CancelExpiredOrder(connection, orderId))
                    return Results.Conflict(new { error = "The Xendit session changed while its order was being canceled. Refresh payment status." });
                paymentStatus = "cancelled";
                orderStatus = "cancelled";
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            app.Logger.LogError(exception, "Could not verify Xendit session for {Reference}.", reference);
            return Results.Json(new { error = "Could not verify payment status. Please refresh shortly." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
    if (!isDemo && provider == "paymongo" && transactionStatus == "pending" && orderStatus != "cancelled")
    {
        var secretKey = PayMongo.GetSecretKey();
        if (secretKey is null) return Results.Json(new { error = "PayMongo is not configured." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        try
        {
            var payment = await PayMongo.GetPaidSessionAsync(secretKey, sessionId, context.RequestAborted);
            if (payment is not null)
            {
                var applied = PaymentSettlement.ApplyPaidPayment(connection, reference, sessionId, payment.PaymentId, payment.AmountCents, payment.FeeCents);
                if (!applied) return Results.Conflict(new { error = "Payment confirmation did not match the order total." });
                paymentStatus = isTest ? "test_paid" : "paid";
                orderStatus = "processing";
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            app.Logger.LogError(exception, "Could not verify PayMongo session for {Reference}.", reference);
            return Results.Json(new { error = "Could not verify payment status. Please refresh shortly." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
    return Results.Ok(new { id = orderId, paymentStatus, status = orderStatus, paymentMethod, isDemo, isTest });
});

app.MapPost("/api/orders/payments/{reference}/demo-confirm", (HttpContext context, string reference) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    if (!PaymentSettings.IsDemoMode)
        return Results.Conflict(new { error = "Simulated payments are only available in demo mode." });
    using var connection = Db.Open();
    using var lookup = connection.CreateCommand();
    lookup.CommandText = """
        SELECT o.id, o.status, p.status, p.is_demo
        FROM orders o JOIN payment_transactions p ON p.order_id=o.id
        WHERE o.collector_id=$collector AND p.reference_number=$reference
        """;
    lookup.Parameters.AddWithValue("$collector", user.Id);
    lookup.Parameters.AddWithValue("$reference", reference);
    using var reader = lookup.ExecuteReader();
    if (!reader.Read()) return Results.NotFound(new { error = "Demo order not found." });
    var orderId = reader.GetInt32(0);
    var orderStatus = reader.GetString(1);
    var transactionStatus = reader.GetString(2);
    var isDemo = reader.GetInt32(3) == 1;
    reader.Close();
    if (!isDemo) return Results.Conflict(new { error = "This is not a demo checkout." });
    if (transactionStatus == "paid")
        return Results.Ok(new { id = orderId, paymentStatus = "demo_paid", status = orderStatus, demo = true });
    if (transactionStatus != "pending")
        return Results.Conflict(new { error = "This demo checkout is no longer available." });
    using var transaction = connection.BeginTransaction();
    using var confirm = connection.CreateCommand();
    confirm.Transaction = transaction;
    confirm.CommandText = """
        UPDATE payment_transactions SET status='paid'
        WHERE order_id=$order AND is_demo=1 AND status='pending'
        """;
    confirm.Parameters.AddWithValue("$order", orderId);
    if (confirm.ExecuteNonQuery() != 1)
        return Results.Conflict(new { error = "The demo checkout changed. Refresh and try again." });
    transaction.Commit();
    return Results.Ok(new { id = orderId, paymentStatus = "demo_paid", status = orderStatus, demo = true });
});

app.MapPost("/api/orders/payments/{reference}/cancel", async (HttpContext context, string reference) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var lookup = connection.CreateCommand();
    lookup.CommandText = """
        SELECT o.id,
               CASE WHEN p.status='expired' THEN 'cancelled'
                    WHEN p.is_demo=1 AND p.status='paid' THEN 'demo_paid'
                    WHEN p.is_demo=1 THEN 'demo_pending'
                    WHEN p.is_test=1 AND p.status='paid' THEN 'test_paid'
                    WHEN p.is_test=1 THEN 'test_pending'
                    ELSE o.payment_status END,
               o.status, p.checkout_session_id, p.is_demo, p.status, p.provider
        FROM orders o JOIN payment_transactions p ON p.order_id=o.id
        WHERE o.collector_id=$collector AND p.reference_number=$reference
        """;
    lookup.Parameters.AddWithValue("$collector", user.Id);
    lookup.Parameters.AddWithValue("$reference", reference);
    using var reader = lookup.ExecuteReader();
    if (!reader.Read()) return Results.NotFound(new { error = "Payment order not found." });
    var orderId = reader.GetInt32(0);
    var paymentStatus = reader.GetString(1);
    var orderStatus = reader.GetString(2);
    var sessionId = reader.GetString(3);
    var isDemo = reader.GetInt32(4) == 1;
    var transactionStatus = reader.GetString(5);
    var provider = reader.GetString(6);
    reader.Close();
    if (isDemo && transactionStatus == "paid")
        return Results.Ok(new { id = orderId, paymentStatus = "demo_paid", status = orderStatus });
    if (paymentStatus is "paid" or "test_paid") return Results.Ok(new { id = orderId, paymentStatus, status = orderStatus });
    if (orderStatus == "cancelled") return Results.Ok(new { id = orderId, paymentStatus, status = orderStatus });
    if (isDemo)
    {
        if (!PaymentSettlement.CancelDemoOrder(connection, orderId))
            return Results.Conflict(new { error = "The demo order could not be canceled. Refresh and try again." });
        return Results.Ok(new { id = orderId, paymentStatus = "cancelled", status = "cancelled", demo = true });
    }
    if (provider == "xendit")
    {
        if (transactionStatus != "pending")
            return Results.Conflict(new { error = "This Xendit payment session is no longer pending." });
        var xenditSecretKey = Xendit.GetSecretKey();
        if (xenditSecretKey is null) return Results.Json(new { error = "Xendit is not configured for test payments." }, statusCode: StatusCodes.Status503ServiceUnavailable);
        try
        {
            var session = await Xendit.GetSessionAsync(xenditSecretKey, sessionId, context.RequestAborted);
            if (session.ReferenceId != reference)
                return Results.Conflict(new { error = "Xendit session reference did not match the order." });
            if (session.Status == "ACTIVE")
                session = await Xendit.CancelSessionAsync(xenditSecretKey, sessionId, context.RequestAborted);
            if (session.Status == "COMPLETED")
            {
                if (session.PaymentId is null)
                    return Results.Json(new { error = "Xendit completed the session without a payment ID." }, statusCode: StatusCodes.Status502BadGateway);
                if (!PaymentSettlement.ApplyPaidPayment(connection, reference, sessionId,
                        session.PaymentId, session.AmountCents, 0, "xendit"))
                    return Results.Conflict(new { error = "Payment confirmation did not match the order total." });
                return Results.Ok(new { id = orderId, paymentStatus = "test_paid", status = "processing", test = true });
            }
            if (session.Status is "EXPIRED" or "CANCELED")
            {
                if (!PaymentSettlement.CancelExpiredOrder(connection, orderId))
                    return Results.Conflict(new { error = "The Xendit session changed while its order was being canceled. Refresh your account." });
                return Results.Ok(new { id = orderId, paymentStatus = "cancelled", status = "cancelled", test = true });
            }
            return Results.Conflict(new { error = "Xendit has not confirmed that this payment session can be canceled. Refresh payment status and try again." });
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            app.Logger.LogError(exception, "Could not safely cancel Xendit session for {Reference}.", reference);
            return Results.Json(new { error = "Payment status could not be safely canceled. Refresh your collector account before retrying." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
    var secretKey = PayMongo.GetSecretKey();
    if (secretKey is null) return Results.Json(new { error = "PayMongo is not configured." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    try
    {
        await PayMongo.ExpireCheckoutSessionAsync(secretKey, sessionId, context.RequestAborted);
    }
    catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
    {
        app.Logger.LogError(exception, "Could not expire PayMongo session for {Reference}.", reference);
        return Results.Json(new { error = "Payment status could not be safely canceled. Refresh your collector account before retrying." }, statusCode: StatusCodes.Status502BadGateway);
    }

    if (!PaymentSettlement.CancelExpiredOrder(connection, orderId))
        return Results.Conflict(new { error = "The order changed while cancellation was being processed. Refresh your account." });
    return Results.Ok(new { id = orderId, paymentStatus = "cancelled", status = "cancelled" });
});

app.MapPost("/api/payments/paymongo/webhook", async (HttpContext context) =>
{
    var webhookSecret = Environment.GetEnvironmentVariable("PAYMONGO_WEBHOOK_SECRET");
    if (string.IsNullOrWhiteSpace(webhookSecret))
        return Results.Json(new { error = "PayMongo webhook verification is not configured." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    using var body = new MemoryStream();
    await context.Request.Body.CopyToAsync(body, context.RequestAborted);
    var payload = body.ToArray();
    var signature = context.Request.Headers["Paymongo-Signature"].ToString();
    if (!PayMongo.VerifyWebhookSignature(payload, signature, webhookSecret, PayMongo.IsLiveMode))
        return Results.Unauthorized();
    using var document = JsonDocument.Parse(payload);
    var root = document.RootElement;
    if (!root.TryGetProperty("data", out var envelope) ||
        !envelope.TryGetProperty("type", out var typeElement) ||
        typeElement.GetString() != "checkout_session.payment.paid")
        return Results.Ok(new { received = true });
    if (envelope.TryGetProperty("livemode", out var livemodeElement) &&
        livemodeElement.ValueKind is JsonValueKind.True or JsonValueKind.False &&
        livemodeElement.GetBoolean() != PayMongo.IsLiveMode)
        return Results.Unauthorized();
    if (!envelope.TryGetProperty("data", out var sessionData) ||
        !sessionData.TryGetProperty("id", out var sessionElement) ||
        !sessionData.TryGetProperty("attributes", out var sessionAttributes) ||
        !sessionAttributes.TryGetProperty("reference_number", out var referenceElement) ||
        !sessionAttributes.TryGetProperty("payments", out var paymentsElement) ||
        paymentsElement.ValueKind != JsonValueKind.Array)
        return Results.BadRequest(new { error = "Invalid payment event." });
    var paidPayment = paymentsElement.EnumerateArray().FirstOrDefault(payment =>
        payment.TryGetProperty("attributes", out var attributes) &&
        attributes.TryGetProperty("status", out var status) && status.GetString() == "paid");
    if (paidPayment.ValueKind != JsonValueKind.Object ||
        !paidPayment.TryGetProperty("id", out var paymentIdElement) ||
        string.IsNullOrWhiteSpace(paymentIdElement.GetString()) ||
        !paidPayment.TryGetProperty("attributes", out var paidAttributes) ||
        !paidAttributes.TryGetProperty("amount", out var amountElement) ||
        !amountElement.TryGetInt64(out var amountCents) ||
        !paidAttributes.TryGetProperty("currency", out var currencyElement) ||
        currencyElement.GetString() != "PHP")
        return Results.BadRequest(new { error = "Paid payment details are missing." });
    var feeCents = paidAttributes.TryGetProperty("fee", out var feeElement) && feeElement.TryGetInt64(out var fee)
        ? fee
        : 0L;
    using var database = Db.Open();
    var applied = PaymentSettlement.ApplyPaidPayment(database, referenceElement.GetString() ?? "", sessionElement.GetString() ?? "",
        paymentIdElement.GetString() ?? "", amountCents, feeCents);
    if (!applied) return Results.Conflict(new { error = "Payment event did not match a pending order." });
    app.Logger.LogInformation("PayMongo payment for order reference {Reference} confirmed.", referenceElement.GetString());
    return Results.Ok(new { received = true });
});

app.MapPost("/api/payments/xendit/webhook", async (HttpContext context) =>
{
    var expectedToken = Environment.GetEnvironmentVariable("XENDIT_WEBHOOK_TOKEN");
    if (string.IsNullOrWhiteSpace(expectedToken))
        return Results.Json(new { error = "Xendit webhook verification is not configured." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    if (!Xendit.VerifyCallbackToken(context.Request.Headers["x-callback-token"].ToString(), expectedToken))
        return Results.Unauthorized();

    using var body = new MemoryStream();
    await context.Request.Body.CopyToAsync(body, context.RequestAborted);
    JsonDocument document;
    try { document = JsonDocument.Parse(body.ToArray()); }
    catch (JsonException) { return Results.BadRequest(new { error = "Invalid Xendit event payload." }); }
    using (document)
    {
        var root = document.RootElement;
        if (!root.TryGetProperty("event", out var eventElement) ||
            eventElement.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("data", out var session) || session.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { error = "Invalid Xendit event payload." });
        var eventType = eventElement.GetString();
        if (eventType is not ("payment_session.completed" or "payment_session.expired"))
            return Results.Ok(new { received = true });
        if (!session.TryGetProperty("session_type", out var sessionType) ||
            sessionType.ValueKind != JsonValueKind.String || sessionType.GetString() != "PAY")
            return Results.Ok(new { received = true });
        if (!session.TryGetProperty("payment_session_id", out var sessionIdElement) ||
            sessionIdElement.ValueKind != JsonValueKind.String ||
            !session.TryGetProperty("reference_id", out var referenceElement) ||
            referenceElement.ValueKind != JsonValueKind.String ||
            !session.TryGetProperty("status", out var statusElement) ||
            statusElement.ValueKind != JsonValueKind.String ||
            !session.TryGetProperty("currency", out var currencyElement) ||
            currencyElement.ValueKind != JsonValueKind.String ||
            currencyElement.GetString() != "PHP" ||
            !session.TryGetProperty("amount", out var amountElement) ||
            !amountElement.TryGetDecimal(out var amount) || amount < 0 || amount > 1_000_000m)
            return Results.BadRequest(new { error = "Xendit session details are incomplete." });

        var sessionId = sessionIdElement.GetString()!;
        var reference = referenceElement.GetString()!;
        var status = statusElement.GetString()!;
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(reference))
            return Results.BadRequest(new { error = "Xendit session identifiers are missing." });
        using var connection = Db.Open();
        if (eventType == "payment_session.completed" && status == "COMPLETED" &&
            session.TryGetProperty("payment_id", out var paymentElement) &&
            paymentElement.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(paymentElement.GetString()))
        {
            var amountCents = decimal.ToInt64(decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));
            var applied = PaymentSettlement.ApplyPaidPayment(connection, reference, sessionId,
                paymentElement.GetString()!, amountCents, 0, "xendit");
            if (!applied)
            {
                app.Logger.LogWarning("Xendit completed session did not match a pending order: {Reference}.", reference);
                return Results.Conflict(new { error = "Xendit payment did not match a pending order." });
            }
            app.Logger.LogInformation("Xendit payment for order reference {Reference} confirmed.", reference);
            return Results.Ok(new { received = true });
        }
        if (eventType == "payment_session.expired" && status == "EXPIRED")
        {
            var orderId = Db.ScalarInt(connection, """
                SELECT COALESCE((
                    SELECT order_id FROM payment_transactions
                    WHERE reference_number=$reference AND checkout_session_id=$session AND provider='xendit'
                ),0)
                """, ("$reference", reference), ("$session", sessionId));
            if (orderId == 0) return Results.Ok(new { received = true });
            var canceled = PaymentSettlement.CancelExpiredOrder(connection, orderId);
            var alreadyPaid = Db.ScalarInt(connection, """
                SELECT CASE WHEN payment_status='paid' THEN 1 ELSE 0 END FROM orders WHERE id=$order
                """, ("$order", orderId)) == 1;
            if (!canceled && !alreadyPaid)
            {
                app.Logger.LogWarning("Xendit expired session could not be matched or released: {Reference}.", reference);
                return Results.Conflict(new { error = "Xendit expired session did not match a pending order." });
            }
            return Results.Ok(new { received = true });
        }
        return Results.BadRequest(new { error = "Xendit event status did not match the event type." });
    }
});

app.MapGet("/api/collector/orders", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT o.id, o.status,
               CASE WHEN p.status='expired' THEN 'cancelled'
                    WHEN p.is_demo=1 AND p.status='paid' THEN 'demo_paid'
                    WHEN p.is_demo=1 THEN 'demo_pending'
                    WHEN p.is_test=1 AND p.status='paid' THEN 'test_paid'
                    WHEN p.is_test=1 THEN 'test_pending'
                    WHEN p.status='pending' THEN 'awaiting_payment'
                    ELSE COALESCE(p.status, o.payment_status) END,
               o.total, o.created_at,
               oi.artwork_id, a.title, a.image_url, oi.quantity, oi.unit_price, oi.print_size, p.payment_method
        FROM orders o JOIN order_items oi ON oi.order_id = o.id JOIN artworks a ON a.id = oi.artwork_id
        LEFT JOIN payment_transactions p ON p.order_id=o.id
        WHERE o.collector_id = $collector ORDER BY o.created_at DESC
        """;
    command.Parameters.AddWithValue("$collector", user.Id);
    using var reader = command.ExecuteReader();
    var orders = new List<object>();
    while (reader.Read()) orders.Add(new { id = reader.GetInt32(0), status = reader.GetString(1), paymentStatus = reader.GetString(2), total = reader.GetDouble(3), createdAt = reader.GetString(4), artworkId = reader.GetInt32(5), artwork = reader.GetString(6), imageUrl = reader.GetString(7), quantity = reader.GetInt32(8), price = reader.GetDouble(9), printSize = reader.GetString(10), paymentMethod = Db.NullableString(reader, 11) });
    return Results.Ok(orders);
});

app.MapGet("/api/artist/dashboard", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    using var connection = Db.Open();
    var artworkCount = Db.ScalarInt(connection, "SELECT COUNT(*) FROM artworks WHERE artist_id = $id AND status = 'published'", ("$id", user.Id));
    var available = Db.ScalarInt(connection, "SELECT COALESCE(SUM(stock),0) FROM artworks WHERE artist_id = $id AND status = 'published'", ("$id", user.Id));
    var commissions = Db.ScalarInt(connection, "SELECT COUNT(*) FROM commissions WHERE artist_id = $id AND status IN ('New','Negotiating','In progress')", ("$id", user.Id));
    const string financialOrderFilter = """
        FROM order_items oi
        LEFT JOIN order_item_commissions ic ON ic.order_item_id=oi.id
        JOIN orders o ON o.id=oi.order_id
        JOIN artworks a ON a.id=oi.artwork_id
        WHERE a.artist_id=$id AND o.payment_status='paid'
          AND (($test=1 AND EXISTS (
              SELECT 1 FROM payment_transactions p WHERE p.order_id=o.id AND p.is_test=1 AND p.is_demo=0
          )) OR ($test=0 AND NOT EXISTS (
              SELECT 1 FROM payment_transactions p WHERE p.order_id=o.id AND (p.is_demo=1 OR p.is_test=1)
          )))
        """;
    var sales = Db.ScalarDouble(connection, "SELECT COALESCE(SUM(COALESCE(ic.gross_cents, CAST(oi.quantity * oi.unit_price * 100 AS INTEGER))),0)/100.0 " + financialOrderFilter,
        ("$id", user.Id), ("$test", 0));
    var platformCommission = Db.ScalarDouble(connection, "SELECT COALESCE(SUM(ic.commission_cents),0)/100.0 " + financialOrderFilter,
        ("$id", user.Id), ("$test", 0));
    var artistNetEarnings = Db.ScalarDouble(connection, "SELECT COALESCE(SUM(COALESCE(ic.artist_net_cents, CAST(oi.quantity * oi.unit_price * 100 AS INTEGER))),0)/100.0 " + financialOrderFilter,
        ("$id", user.Id), ("$test", 0));
    var testGrossSales = Db.ScalarDouble(connection, "SELECT COALESCE(SUM(COALESCE(ic.gross_cents, CAST(oi.quantity * oi.unit_price * 100 AS INTEGER))),0)/100.0 " + financialOrderFilter,
        ("$id", user.Id), ("$test", 1));
    var testCommission = Db.ScalarDouble(connection, "SELECT COALESCE(SUM(ic.commission_cents),0)/100.0 " + financialOrderFilter,
        ("$id", user.Id), ("$test", 1));
    var testNetEarnings = Db.ScalarDouble(connection, "SELECT COALESCE(SUM(COALESCE(ic.artist_net_cents, CAST(oi.quantity * oi.unit_price * 100 AS INTEGER))),0)/100.0 " + financialOrderFilter,
        ("$id", user.Id), ("$test", 1));
    var orders = Db.ScalarInt(connection, "SELECT COUNT(DISTINCT o.id) FROM orders o JOIN order_items oi ON oi.order_id=o.id JOIN artworks a ON a.id=oi.artwork_id WHERE a.artist_id=$id AND NOT EXISTS (SELECT 1 FROM payment_transactions p WHERE p.order_id=o.id AND (p.is_demo=1 OR p.is_test=1))", ("$id", user.Id));
    var testOrders = Db.ScalarInt(connection, "SELECT COUNT(DISTINCT o.id) FROM orders o JOIN order_items oi ON oi.order_id=o.id JOIN artworks a ON a.id=oi.artwork_id JOIN payment_transactions p ON p.order_id=o.id WHERE a.artist_id=$id AND o.payment_status='paid' AND p.is_test=1 AND p.is_demo=0", ("$id", user.Id));
    return Results.Ok(new { user, artworkCount, availableInventory = available, openCommissions = commissions, grossSales = sales, platformCommission, artistNetEarnings, orderCount = orders, testGrossSales, testCommission, testNetEarnings, testOrderCount = testOrders });
});

app.MapGet("/api/artist/artworks", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = Db.ArtworkSelect + " WHERE a.artist_id = $artist AND a.status != 'archived' ORDER BY a.created_at DESC";
    command.Parameters.AddWithValue("$artist", user.Id);
    using var reader = command.ExecuteReader();
    var items = new List<object>();
    while (reader.Read()) items.Add(Db.ArtworkObject(reader));
    return Results.Ok(items);
});

app.MapPost("/api/artist/uploads", async (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();

    const long maxImageSize = 8 * 1024 * 1024;
    var bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
    if (bodySizeFeature is { IsReadOnly: false }) bodySizeFeature.MaxRequestBodySize = maxImageSize + 64 * 1024;
    if (context.Request.ContentLength > maxImageSize + 64 * 1024)
        return Results.BadRequest(new { error = "Image files must be 8 MB or smaller." });
    if (!context.Request.HasFormContentType)
        return Results.BadRequest(new { error = "Choose an image file to upload." });

    var form = await context.Request.ReadFormAsync(context.RequestAborted);
    var file = form.Files.GetFile("image");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "Choose an image file to upload." });
    if (file.Length > maxImageSize)
        return Results.BadRequest(new { error = "Image files must be 8 MB or smaller." });

    await using var input = file.OpenReadStream();
    var header = new byte[12];
    var bytesRead = await input.ReadAsync(header, context.RequestAborted);
    var extension = DetectArtworkImageExtension(header.AsSpan(0, bytesRead));
    if (extension is null)
        return Results.BadRequest(new { error = "Upload a valid JPEG, PNG, or WebP image." });

    var fileName = Guid.NewGuid().ToString("N") + extension;
    var filePath = Path.Combine(uploadDirectory, fileName);
    input.Position = 0;
    await using (var output = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await input.CopyToAsync(output, context.RequestAborted);

    return Results.Ok(new { imageUrl = "/uploads/" + fileName });
});

app.MapPost("/api/artist/artworks", (HttpContext context, ArtworkRequest request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    var invalid = ValidateArtwork(request);
    if (invalid is not null) return Results.BadRequest(new { error = invalid });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO artworks (artist_id, title, category, medium, description, price, image_url, edition_size, stock, status)
        VALUES ($artist, $title, $category, $medium, $description, $price, $image, $edition, $stock, $status)
        """;
    BindArtwork(command, user.Id, request);
    command.ExecuteNonQuery();
    var artworkId = Db.LastInsertId(connection);
    return Results.Created($"/api/artworks/{artworkId}", new { id = artworkId });
});

app.MapPut("/api/artist/artworks/{id:int}", (HttpContext context, int id, ArtworkRequest request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    var invalid = ValidateArtwork(request);
    if (invalid is not null) return Results.BadRequest(new { error = invalid });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        UPDATE artworks SET title=$title, category=$category, medium=$medium, description=$description,
            price=$price, image_url=$image, edition_size=$edition, stock=$stock, status=$status
        WHERE id=$id AND artist_id=$artist AND status != 'archived'
        """;
    BindArtwork(command, user.Id, request);
    command.Parameters.AddWithValue("$id", id);
    if (command.ExecuteNonQuery() == 0) return Results.NotFound(new { error = "Artwork not found." });
    return Results.Ok(new { updated = true });
});

app.MapDelete("/api/artist/artworks/{id:int}", (HttpContext context, int id) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE artworks SET status='archived' WHERE id=$id AND artist_id=$artist";
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$artist", user.Id);
    if (command.ExecuteNonQuery() == 0) return Results.NotFound(new { error = "Artwork not found." });
    return Results.Ok(new { archived = true });
});

app.MapGet("/api/artist/commissions", (HttpContext context, string? status) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.id, c.collector_id, u.name, c.title, c.details, c.budget, c.due_date,
               c.reference_image, c.status, c.artist_message, c.collector_message, c.created_at
        FROM commissions c JOIN users u ON u.id=c.collector_id
        WHERE c.artist_id=$artist AND ($status IS NULL OR c.status=$status)
        ORDER BY CASE c.status WHEN 'New' THEN 0 WHEN 'Negotiating' THEN 1 WHEN 'In progress' THEN 2 ELSE 3 END, c.created_at DESC
        """;
    command.Parameters.AddWithValue("$artist", user.Id);
    command.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
    using var reader = command.ExecuteReader();
    var list = new List<object>();
    while (reader.Read()) list.Add(new { id = reader.GetInt32(0), collectorId = reader.GetInt32(1), collector = reader.GetString(2), title = reader.GetString(3), details = reader.GetString(4), budget = reader.GetDouble(5), dueDate = reader.GetString(6), referenceImage = Db.NullableString(reader, 7), status = reader.GetString(8), artistMessage = Db.NullableString(reader, 9), collectorMessage = Db.NullableString(reader, 10), createdAt = reader.GetString(11) });
    return Results.Ok(list);
});

app.MapPatch("/api/artist/commissions/{id:int}", (HttpContext context, int id, CommissionUpdate request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    var allowed = new[] { "Negotiating", "In progress", "Done", "Declined" };
    var message = request.Message?.Trim();
    if ((request.Status is null && string.IsNullOrWhiteSpace(message)) ||
        (request.Status is not null && !allowed.Contains(request.Status, StringComparer.Ordinal)))
        return Results.BadRequest(new { error = "Choose a valid status or enter a message." });
    if (request.Budget is <= 0 or > 1000000)
        return Results.BadRequest(new { error = "Budget must be greater than zero." });
    if (message is { Length: > 3000 })
        return Results.BadRequest(new { error = "Messages must be 3000 characters or fewer." });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        UPDATE commissions
        SET status=COALESCE($status, status), budget=COALESCE($budget, budget),
            artist_message=COALESCE(NULLIF($message, ''), artist_message)
        WHERE id=$id AND artist_id=$artist
        """;
    command.Parameters.AddWithValue("$status", (object?)request.Status ?? DBNull.Value);
    command.Parameters.AddWithValue("$budget", (object?)request.Budget ?? DBNull.Value);
    command.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$artist", user.Id);
    if (command.ExecuteNonQuery() == 0) return Results.NotFound(new { error = "Commission not found." });
    return Results.Ok(new { updated = true });
});

app.MapGet("/api/collector/commissions", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.id, c.artist_id, u.name, c.title, c.details, c.budget, c.due_date,
               c.reference_image, c.status, c.artist_message, c.collector_message, c.created_at
        FROM commissions c JOIN users u ON u.id=c.artist_id
        WHERE c.collector_id=$collector
        ORDER BY c.created_at DESC
        """;
    command.Parameters.AddWithValue("$collector", user.Id);
    using var reader = command.ExecuteReader();
    var list = new List<object>();
    while (reader.Read()) list.Add(new { id = reader.GetInt32(0), artistId = reader.GetInt32(1), artist = reader.GetString(2), title = reader.GetString(3), details = reader.GetString(4), budget = reader.GetDouble(5), dueDate = reader.GetString(6), referenceImage = Db.NullableString(reader, 7), status = reader.GetString(8), artistMessage = Db.NullableString(reader, 9), collectorMessage = Db.NullableString(reader, 10), createdAt = reader.GetString(11) });
    return Results.Ok(list);
});

app.MapPatch("/api/collector/commissions/{id:int}", (HttpContext context, int id, CommissionReply request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    var message = request.Message?.Trim();
    if (string.IsNullOrWhiteSpace(message) || message.Length > 3000)
        return Results.BadRequest(new { error = "Enter a message of 1 to 3000 characters." });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE commissions SET collector_message=$message WHERE id=$id AND collector_id=$collector";
    command.Parameters.AddWithValue("$message", message);
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$collector", user.Id);
    if (command.ExecuteNonQuery() == 0) return Results.NotFound(new { error = "Commission not found." });
    return Results.Ok(new { updated = true });
});

app.MapPost("/api/collector/commissions", (HttpContext context, CommissionCreate request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    if (request.ArtistId < 1 || string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 150 ||
        string.IsNullOrWhiteSpace(request.Details) || request.Details.Length > 3000 ||
        request.Budget is <= 0 or > 1000000 || !DateOnly.TryParse(request.DueDate, out _))
        return Results.BadRequest(new { error = "Enter a title, description, valid artist, budget, and due date." });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO commissions (artist_id, collector_id, title, details, budget, due_date, reference_image)
        SELECT id, $collector, $title, $details, $budget, $due, $image
        FROM users WHERE id=$artist AND role='artist'
        """;
    command.Parameters.AddWithValue("$collector", user.Id);
    command.Parameters.AddWithValue("$artist", request.ArtistId);
    command.Parameters.AddWithValue("$title", request.Title.Trim());
    command.Parameters.AddWithValue("$details", request.Details.Trim());
    command.Parameters.AddWithValue("$budget", request.Budget);
    command.Parameters.AddWithValue("$due", request.DueDate);
    command.Parameters.AddWithValue("$image", (object?)request.ReferenceImage ?? DBNull.Value);
    if (command.ExecuteNonQuery() == 0) return Results.NotFound(new { error = "Artist not found." });
    var commissionId = Db.LastInsertId(connection);
    return Results.Created($"/api/collector/commissions/{commissionId}", new { id = commissionId, status = "New" });
});

app.MapGet("/api/artist/orders", (HttpContext context) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT o.id, u.name, o.status,
               CASE WHEN p.status='expired' THEN 'cancelled'
                    WHEN p.is_demo=1 AND p.status='paid' THEN 'demo_paid'
                    WHEN p.is_demo=1 THEN 'demo_pending'
                    WHEN p.is_test=1 AND p.status='paid' THEN 'test_paid'
                    WHEN p.is_test=1 THEN 'test_pending'
                    WHEN p.status='pending' THEN 'awaiting_payment'
                    ELSE o.payment_status END,
               oi.quantity * oi.unit_price, o.created_at,
               o.shipping_name, o.shipping_address, o.shipping_city, o.shipping_postal_code,
               a.title, a.image_url, oi.quantity, oi.print_size, p.payment_method,
               COALESCE(ic.gross_cents, CAST(oi.quantity * oi.unit_price * 100 AS INTEGER)),
               COALESCE(ic.commission_cents, 0),
               COALESCE(ic.artist_net_cents, CAST(oi.quantity * oi.unit_price * 100 AS INTEGER)),
               COALESCE(p.is_demo, 0), COALESCE(p.is_test, 0)
        FROM orders o JOIN users u ON u.id=o.collector_id
        JOIN order_items oi ON oi.order_id=o.id JOIN artworks a ON a.id=oi.artwork_id
        LEFT JOIN order_item_commissions ic ON ic.order_item_id=oi.id
        LEFT JOIN payment_transactions p ON p.order_id=o.id
        WHERE a.artist_id=$artist ORDER BY o.created_at DESC
        """;
    command.Parameters.AddWithValue("$artist", user.Id);
    using var reader = command.ExecuteReader();
    var orders = new List<object>();
    while (reader.Read()) orders.Add(new { id = reader.GetInt32(0), collector = reader.GetString(1), status = reader.GetString(2), paymentStatus = reader.GetString(3), total = reader.GetDouble(4), createdAt = reader.GetString(5), shippingName = reader.GetString(6), address = reader.GetString(7), city = reader.GetString(8), postalCode = reader.GetString(9), artwork = reader.GetString(10), imageUrl = reader.GetString(11), quantity = reader.GetInt32(12), printSize = reader.GetString(13), paymentMethod = Db.NullableString(reader, 14), grossSales = reader.GetInt64(15) / 100m, platformCommission = reader.GetInt64(16) / 100m, artistNet = reader.GetInt64(17) / 100m, isDemo = reader.GetInt32(18) != 0, isTest = reader.GetInt32(19) != 0 });
    return Results.Ok(orders);
});

app.MapPatch("/api/artist/orders/{id:int}", (HttpContext context, int id, OrderStatusRequest request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    if (request.Status is not ("shipped" or "delivered")) return Results.BadRequest(new { error = "Status must be shipped or delivered." });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        UPDATE orders SET status=$status
        WHERE id=$id AND EXISTS (
            SELECT 1 FROM order_items oi JOIN artworks a ON a.id=oi.artwork_id
            WHERE oi.order_id=orders.id AND a.artist_id=$artist
        ) AND NOT EXISTS (
            SELECT 1 FROM payment_transactions p WHERE p.order_id=orders.id AND (p.is_demo=1 OR p.is_test=1)
        ) AND (payment_status='paid' OR (payment_method='cash_on_delivery' AND NOT EXISTS (
            SELECT 1 FROM payment_transactions p WHERE p.order_id=orders.id
        )))
        """;
    command.Parameters.AddWithValue("$status", request.Status);
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$artist", user.Id);
    if (command.ExecuteNonQuery() == 0) return Results.Conflict(new { error = "Order not found or payment is not confirmed." });
    return Results.Ok(new { updated = true, status = request.Status });
});

app.MapPut("/api/collector/profile", (HttpContext context, ProfileUpdate request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "collector") return Forbidden();
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 100 || (request.Bio?.Length ?? 0) > 2000 || (request.Location?.Length ?? 0) > 100)
        return Results.BadRequest(new { error = "Enter a valid name, bio, and location." });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE users SET name=$name,bio=$bio,location=$location WHERE id=$id";
    command.Parameters.AddWithValue("$name", request.Name.Trim());
    command.Parameters.AddWithValue("$bio", request.Bio?.Trim() ?? "");
    command.Parameters.AddWithValue("$location", request.Location?.Trim() ?? "");
    command.Parameters.AddWithValue("$id", user.Id);
    command.ExecuteNonQuery();
    return Results.Ok(new { updated = true });
});

app.MapPut("/api/artist/profile", (HttpContext context, ProfileUpdate request) =>
{
    var user = Db.CurrentUser(context);
    if (user is null) return Unauthorized();
    if (user.Role != "artist") return Forbidden();
    if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 100 || (request.Bio?.Length ?? 0) > 2000 || (request.Location?.Length ?? 0) > 100)
        return Results.BadRequest(new { error = "Enter a valid name, bio, and location." });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE users SET name=$name,bio=$bio,location=$location WHERE id=$id";
    command.Parameters.AddWithValue("$name", request.Name.Trim());
    command.Parameters.AddWithValue("$bio", request.Bio?.Trim() ?? "");
    command.Parameters.AddWithValue("$location", request.Location?.Trim() ?? "");
    command.Parameters.AddWithValue("$id", user.Id);
    command.ExecuteNonQuery();
    return Results.Ok(new { updated = true });
});

app.MapPost("/api/newsletter", (NewsletterRequest request) =>
{
    var email = request.Email?.Trim().ToLowerInvariant();
    if (!ValidEmail(email)) return Results.BadRequest(new { error = "Enter a valid email address." });
    using var connection = Db.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "INSERT OR IGNORE INTO newsletter_subscribers (email) VALUES ($email)";
    command.Parameters.AddWithValue("$email", email!);
    command.ExecuteNonQuery();
    return Results.Ok(new { subscribed = true });
});

app.Run();

static IResult Unauthorized() => Results.Json(new { error = "Sign in to continue." }, statusCode: StatusCodes.Status401Unauthorized);
static IResult Forbidden() => Results.Json(new { error = "This action is not available for your account type." }, statusCode: StatusCodes.Status403Forbidden);
static bool IsLoopbackHost(string host) =>
    host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
    host.Equals("127.0.0.1", StringComparison.Ordinal) ||
    host.Equals("::1", StringComparison.Ordinal);

static bool ValidEmail(string? email)
{
    if (string.IsNullOrWhiteSpace(email) || email.Length > 254) return false;
    try { return new MailAddress(email).Address.Equals(email, StringComparison.OrdinalIgnoreCase); }
    catch (FormatException) { return false; }
}
static string? ValidateArtwork(ArtworkRequest request)
{
    if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 150) return "Title is required and must be at most 150 characters.";
    if (string.IsNullOrWhiteSpace(request.Category) || request.Category.Trim().Length > 80) return "A valid category is required.";
    if (request.Price is < 0 or > 10000000) return "Enter a price from 0 to 10,000,000.";
    if (request.Stock is < 0 or > 100000) return "Enter stock from 0 to 100,000.";
    if (request.Status is not ("published" or "draft")) return "Status must be published or draft.";
    if (string.IsNullOrWhiteSpace(request.ImageUrl) ||
        !(request.ImageUrl.StartsWith("/assets/", StringComparison.Ordinal) ||
          request.ImageUrl.StartsWith("assets/", StringComparison.Ordinal) ||
          request.ImageUrl.StartsWith("/uploads/", StringComparison.Ordinal) ||
          request.ImageUrl.StartsWith("uploads/", StringComparison.Ordinal)) ||
        request.ImageUrl.Contains("..", StringComparison.Ordinal) ||
        request.ImageUrl.Contains('\\'))
        return "Choose an image from the local assets folder or upload an artwork image.";
    if ((request.Description?.Length ?? 0) > 3000 || (request.Medium?.Length ?? 0) > 100) return "Artwork details are too long.";
    return null;
}
static string? DetectArtworkImageExtension(ReadOnlySpan<byte> header)
{
    if (header.Length >= 8 &&
        header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        return ".png";
    if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        return ".jpg";
    if (header.Length >= 12 &&
        header[..4].SequenceEqual("RIFF"u8) &&
        header[8..12].SequenceEqual("WEBP"u8))
        return ".webp";
    return null;
}
static void BindArtwork(SqliteCommand command, int artistId, ArtworkRequest request)
{
    command.Parameters.AddWithValue("$artist", artistId);
    command.Parameters.AddWithValue("$title", request.Title!.Trim());
    command.Parameters.AddWithValue("$category", request.Category!.Trim());
    command.Parameters.AddWithValue("$medium", (object?)request.Medium?.Trim() ?? DBNull.Value);
    command.Parameters.AddWithValue("$description", (object?)request.Description?.Trim() ?? DBNull.Value);
    command.Parameters.AddWithValue("$price", request.Price);
    command.Parameters.AddWithValue("$image", request.ImageUrl!.Trim());
    command.Parameters.AddWithValue("$edition", (object?)request.EditionSize ?? DBNull.Value);
    command.Parameters.AddWithValue("$stock", request.Stock);
    command.Parameters.AddWithValue("$status", request.Status);
}
static IResult IssueSession(SqliteConnection connection, int userId, User? existing = null)
{
    var user = existing ?? Db.GetUser(connection, userId);
    if (user is null) return Results.Problem("The new account could not be loaded.");
    var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
    var expires = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
    using var command = connection.CreateCommand();
    command.CommandText = "INSERT INTO sessions (token_hash, user_id, expires_at) VALUES ($hash, $user, $expires)";
    command.Parameters.AddWithValue("$hash", Db.HashToken(token));
    command.Parameters.AddWithValue("$user", userId);
    command.Parameters.AddWithValue("$expires", expires);
    command.ExecuteNonQuery();
    return Results.Ok(new { token, expiresAt = expires, user });
}

public sealed record RegisterRequest(string? Name, string? Email, string? Password, string? Role);
public sealed record LoginRequest(string? Email, string? Password, string? Role);
public sealed record ArtworkRequest(string? Title, string? Category, string? Medium, string? Description, double Price, string? ImageUrl, int? EditionSize, int Stock, string Status = "published");
public sealed record CartItemRequest(int ArtworkId, int Quantity, string? PrintSize);
public sealed record CartQuantityRequest(int Quantity);
public sealed record CheckoutRequest(string? ShippingName, string? Address, string? City, string? PostalCode, string PaymentMethod = "card");
public sealed record CommissionUpdate(string? Status, double? Budget, string? Message);
public sealed record CommissionReply(string? Message);
public sealed record CommissionCreate(int ArtistId, string? Title, string? Details, double Budget, string? DueDate, string? ReferenceImage);
public sealed record OrderStatusRequest(string? Status);
public sealed record ProfileUpdate(string? Name, string? Bio, string? Location);
public sealed record NewsletterRequest(string? Email);
public sealed record User(int Id, string Role, string Name, string Email, string? AvatarUrl, string? Bio, string? Location);

public static class CommissionPolicy
{
    public static bool IsSupportedSize(string size) => NormalizeSize(size) is "18x24" or "30x40" or "50x70";

    public static int GetRateBasisPoints(string size, decimal price)
    {
        var largeOrder = price >= 1000m;
        return NormalizeSize(size) switch
        {
            "18x24" => largeOrder ? 1200 : 1000,
            "30x40" => largeOrder ? 1500 : 1200,
            "50x70" => largeOrder ? 2000 : 1500,
            _ => throw new ArgumentOutOfRangeException(nameof(size), "Unsupported print size.")
        };
    }

    private static string NormalizeSize(string size) => size
        .Replace(" ", "", StringComparison.Ordinal)
        .Replace("×", "x", StringComparison.Ordinal)
        .Replace("cm", "", StringComparison.OrdinalIgnoreCase)
        .ToLowerInvariant();
}

public sealed record PayMongoLineItem(string Name, long Amount, int Quantity);
public sealed record PayMongoCheckout(string SessionId, string CheckoutUrl);
public sealed record PayMongoPaidPayment(string PaymentId, long AmountCents, long FeeCents);

public static class PaymentSettlement
{
    public static bool ApplyPaidPayment(SqliteConnection connection, string reference, string sessionId, string paymentId, long amountCents, long feeCents, string provider = "paymongo")
    {
        using var transaction = connection.BeginTransaction();
        using var lookup = connection.CreateCommand();
        lookup.Transaction = transaction;
        lookup.CommandText = """
            SELECT o.id, CAST(ROUND(o.total * 100) AS INTEGER), o.payment_status, o.status, p.payment_id, p.stock_deducted
            FROM orders o JOIN payment_transactions p ON p.order_id=o.id
            WHERE p.reference_number=$reference AND p.checkout_session_id=$session AND p.provider=$provider AND p.is_demo=0
            """;
        lookup.Parameters.AddWithValue("$reference", reference);
        lookup.Parameters.AddWithValue("$session", sessionId);
        lookup.Parameters.AddWithValue("$provider", provider);
        using var reader = lookup.ExecuteReader();
        if (!reader.Read()) return false;
        var orderId = reader.GetInt32(0);
        var expectedCents = reader.GetInt64(1);
        var currentPaymentStatus = reader.GetString(2);
        var currentOrderStatus = reader.GetString(3);
        var currentPaymentId = Db.NullableString(reader, 4);
        var stockWasDeducted = reader.GetInt32(5) == 1;
        reader.Close();
        if (string.IsNullOrWhiteSpace(paymentId) || amountCents != expectedCents || currentOrderStatus == "cancelled") return false;
        if (currentPaymentStatus == "paid") return currentPaymentId == paymentId;
        if (currentPaymentStatus != "awaiting_payment") return false;

        if (!stockWasDeducted)
        {
            var items = new List<(int ArtworkId, int Quantity)>();
            using (var selectItems = connection.CreateCommand())
            {
                selectItems.Transaction = transaction;
                selectItems.CommandText = "SELECT artwork_id, quantity FROM order_items WHERE order_id=$order";
                selectItems.Parameters.AddWithValue("$order", orderId);
                using var itemReader = selectItems.ExecuteReader();
                while (itemReader.Read()) items.Add((itemReader.GetInt32(0), itemReader.GetInt32(1)));
            }
            foreach (var item in items)
            {
                using var stock = connection.CreateCommand();
                stock.Transaction = transaction;
                stock.CommandText = "UPDATE artworks SET stock=stock-$quantity WHERE id=$artwork AND stock >= $quantity";
                stock.Parameters.AddWithValue("$quantity", item.Quantity);
                stock.Parameters.AddWithValue("$artwork", item.ArtworkId);
                if (stock.ExecuteNonQuery() != 1) return false;
            }
        }

        using var updateOrder = connection.CreateCommand();
        updateOrder.Transaction = transaction;
        updateOrder.CommandText = """
            UPDATE orders SET payment_status='paid', status='processing'
            WHERE id=$order AND payment_status='awaiting_payment' AND status!='cancelled'
            """;
        updateOrder.Parameters.AddWithValue("$order", orderId);
        if (updateOrder.ExecuteNonQuery() != 1) return false;
        using var updatePayment = connection.CreateCommand();
        updatePayment.Transaction = transaction;
        updatePayment.CommandText = """
            UPDATE payment_transactions
            SET status='paid', payment_id=$payment, provider_fee_cents=$fee, paid_at=CURRENT_TIMESTAMP, stock_deducted=1
            WHERE order_id=$order AND status='pending'
            """;
        updatePayment.Parameters.AddWithValue("$payment", paymentId);
        updatePayment.Parameters.AddWithValue("$fee", Math.Max(0, feeCents));
        updatePayment.Parameters.AddWithValue("$order", orderId);
        if (updatePayment.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }

    public static bool CancelExpiredOrder(SqliteConnection connection, int orderId)
    {
        using var transaction = connection.BeginTransaction();
        using var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = """
            UPDATE orders SET status='cancelled'
            WHERE id=$order AND payment_status='awaiting_payment' AND status!='cancelled'
            """;
        claim.Parameters.AddWithValue("$order", orderId);
        if (claim.ExecuteNonQuery() != 1)
        {
            using var state = connection.CreateCommand();
            state.Transaction = transaction;
            state.CommandText = "SELECT status FROM orders WHERE id=$order";
            state.Parameters.AddWithValue("$order", orderId);
            var status = state.ExecuteScalar() as string;
            if (status == "cancelled") return true;
            return false;
        }

        using var restore = connection.CreateCommand();
        restore.Transaction = transaction;
        restore.CommandText = """
            SELECT o.collector_id, p.stock_deducted
            FROM orders o JOIN payment_transactions p ON p.order_id=o.id
            WHERE o.id=$order
            """;
        restore.Parameters.AddWithValue("$order", orderId);
        using var ownerReader = restore.ExecuteReader();
        if (!ownerReader.Read()) return false;
        var collectorId = ownerReader.GetInt32(0);
        var stockWasDeducted = ownerReader.GetInt32(1) == 1;
        ownerReader.Close();
        var purchasedItems = new List<(int ArtworkId, int Quantity, string Size)>();
        using (var items = connection.CreateCommand())
        {
            items.Transaction = transaction;
            items.CommandText = "SELECT artwork_id, quantity, print_size FROM order_items WHERE order_id=$order";
            items.Parameters.AddWithValue("$order", orderId);
            using var reader = items.ExecuteReader();
            while (reader.Read()) purchasedItems.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)));
        }
        foreach (var item in purchasedItems)
        {
            if (stockWasDeducted)
            {
                using var stock = connection.CreateCommand();
                stock.Transaction = transaction;
                stock.CommandText = "UPDATE artworks SET stock=stock+$quantity WHERE id=$artwork";
                stock.Parameters.AddWithValue("$quantity", item.Quantity);
                stock.Parameters.AddWithValue("$artwork", item.ArtworkId);
                if (stock.ExecuteNonQuery() != 1) return false;
            }
            using var cart = connection.CreateCommand();
            cart.Transaction = transaction;
            cart.CommandText = """
                INSERT INTO cart_items (collector_id, artwork_id, quantity, print_size)
                VALUES ($collector, $artwork, MIN($quantity, 20, (SELECT stock FROM artworks WHERE id=$artwork)), $size)
                ON CONFLICT (collector_id, artwork_id, print_size)
                DO UPDATE SET quantity=MIN(20, cart_items.quantity+excluded.quantity,
                    (SELECT stock FROM artworks WHERE id=excluded.artwork_id))
                """;
            cart.Parameters.AddWithValue("$collector", collectorId);
            cart.Parameters.AddWithValue("$artwork", item.ArtworkId);
            cart.Parameters.AddWithValue("$quantity", item.Quantity);
            cart.Parameters.AddWithValue("$size", item.Size);
            cart.ExecuteNonQuery();
        }
        using var expirePayment = connection.CreateCommand();
        expirePayment.Transaction = transaction;
        expirePayment.CommandText = "UPDATE payment_transactions SET status='expired', stock_deducted=0 WHERE order_id=$order AND status='pending' AND is_demo=0";
        expirePayment.Parameters.AddWithValue("$order", orderId);
        if (expirePayment.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }

    public static bool CancelDemoOrder(SqliteConnection connection, int orderId)
    {
        using var transaction = connection.BeginTransaction();
        using var claim = connection.CreateCommand();
        claim.Transaction = transaction;
        claim.CommandText = """
            UPDATE orders SET status='cancelled'
            WHERE id=$order AND payment_status='awaiting_payment' AND status!='cancelled'
              AND EXISTS (SELECT 1 FROM payment_transactions p WHERE p.order_id=orders.id AND p.is_demo=1 AND p.status='pending')
            """;
        claim.Parameters.AddWithValue("$order", orderId);
        if (claim.ExecuteNonQuery() != 1)
        {
            using var state = connection.CreateCommand();
            state.Transaction = transaction;
            state.CommandText = "SELECT status FROM orders WHERE id=$order";
            state.Parameters.AddWithValue("$order", orderId);
            return (state.ExecuteScalar() as string) == "cancelled";
        }

        using var owner = connection.CreateCommand();
        owner.Transaction = transaction;
        owner.CommandText = "SELECT collector_id FROM orders WHERE id=$order";
        owner.Parameters.AddWithValue("$order", orderId);
        var collectorId = Convert.ToInt32(owner.ExecuteScalar());
        var items = new List<(int ArtworkId, int Quantity, string Size)>();
        using (var selectItems = connection.CreateCommand())
        {
            selectItems.Transaction = transaction;
            selectItems.CommandText = "SELECT artwork_id, quantity, print_size FROM order_items WHERE order_id=$order";
            selectItems.Parameters.AddWithValue("$order", orderId);
            using var reader = selectItems.ExecuteReader();
            while (reader.Read()) items.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)));
        }
        foreach (var item in items)
        {
            using var cart = connection.CreateCommand();
            cart.Transaction = transaction;
            cart.CommandText = """
                INSERT INTO cart_items (collector_id, artwork_id, quantity, print_size)
                VALUES ($collector, $artwork, MIN($quantity, 20, (SELECT stock FROM artworks WHERE id=$artwork)), $size)
                ON CONFLICT (collector_id, artwork_id, print_size)
                DO UPDATE SET quantity=MIN(20, cart_items.quantity+excluded.quantity,
                    (SELECT stock FROM artworks WHERE id=excluded.artwork_id))
                """;
            cart.Parameters.AddWithValue("$collector", collectorId);
            cart.Parameters.AddWithValue("$artwork", item.ArtworkId);
            cart.Parameters.AddWithValue("$quantity", item.Quantity);
            cart.Parameters.AddWithValue("$size", item.Size);
            cart.ExecuteNonQuery();
        }
        using var expire = connection.CreateCommand();
        expire.Transaction = transaction;
        expire.CommandText = "UPDATE payment_transactions SET status='expired' WHERE order_id=$order AND is_demo=1 AND status='pending'";
        expire.Parameters.AddWithValue("$order", orderId);
        if (expire.ExecuteNonQuery() != 1) return false;
        transaction.Commit();
        return true;
    }
}

public sealed class PayMongoExpiryWorker(ILogger<PayMongoExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var secretKey = PayMongo.GetSecretKey();
            if (secretKey is null) continue;
            List<(int OrderId, string Reference, string SessionId)> staleOrders = [];
            using (var connection = Db.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT o.id, p.reference_number, p.checkout_session_id
                    FROM orders o JOIN payment_transactions p ON p.order_id=o.id
                    WHERE o.payment_status='awaiting_payment' AND o.status!='cancelled'
                      AND p.provider='paymongo' AND p.is_demo=0
                      AND p.status='pending' AND datetime(o.created_at)<=datetime('now','-30 minutes')
                    ORDER BY o.created_at LIMIT 25
                    """;
                using var reader = command.ExecuteReader();
                while (reader.Read()) staleOrders.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
            }
            foreach (var order in staleOrders)
            {
                try
                {
                    var paid = await PayMongo.GetPaidSessionAsync(secretKey, order.SessionId, stoppingToken);
                    if (paid is not null)
                    {
                        using var connection = Db.Open();
                        if (!PaymentSettlement.ApplyPaidPayment(connection, order.Reference, order.SessionId, paid.PaymentId, paid.AmountCents, paid.FeeCents))
                            logger.LogError("Could not reconcile paid PayMongo order {Reference}.", order.Reference);
                        continue;
                    }
                    var sessionStatus = await PayMongo.GetCheckoutSessionStatusAsync(secretKey, order.SessionId, stoppingToken);
                    if (sessionStatus == "active")
                    {
                        try
                        {
                            await PayMongo.ExpireCheckoutSessionAsync(secretKey, order.SessionId, stoppingToken);
                            sessionStatus = "expired";
                        }
                        catch (HttpRequestException exception)
                        {
                            logger.LogInformation(exception, "PayMongo did not expire pending session for {Reference}; it will be retried.", order.Reference);
                            sessionStatus = await PayMongo.GetCheckoutSessionStatusAsync(secretKey, order.SessionId, stoppingToken);
                        }
                    }
                    if (sessionStatus == "expired")
                    {
                        using var connection = Db.Open();
                        if (!PaymentSettlement.CancelExpiredOrder(connection, order.OrderId))
                            logger.LogWarning("Expired PayMongo order {Reference} could not be released from inventory.", order.Reference);
                    }
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                {
                    logger.LogWarning(exception, "PayMongo cleanup failed for stale order {Reference}; it will be retried.", order.Reference);
                }
                catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
                {
                    logger.LogWarning(exception, "Database was busy while releasing stale order {Reference}; it will be retried.", order.Reference);
                }
            }
        }
    }
}

public sealed class XenditExpiryWorker(ILogger<XenditExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var secretKey = Xendit.GetSecretKey();
            if (secretKey is null) continue;
            var staleOrders = new List<(int OrderId, string Reference, string SessionId)>();
            using (var connection = Db.Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = """
                    SELECT o.id, p.reference_number, p.checkout_session_id
                    FROM orders o JOIN payment_transactions p ON p.order_id=o.id
                    WHERE o.payment_status='awaiting_payment' AND o.status!='cancelled'
                      AND p.provider='xendit' AND p.is_demo=0 AND p.is_test=1 AND p.status='pending'
                      AND datetime(o.created_at)<=datetime('now','-32 minutes')
                    ORDER BY o.created_at LIMIT 25
                    """;
                using var reader = command.ExecuteReader();
                while (reader.Read()) staleOrders.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
            }

            foreach (var order in staleOrders)
            {
                try
                {
                    var session = await Xendit.GetSessionAsync(secretKey, order.SessionId, stoppingToken);
                    if (session.ReferenceId != order.Reference)
                    {
                        logger.LogError("Xendit session reference did not match order {Reference}.", order.Reference);
                        continue;
                    }
                    if (session.Status == "ACTIVE")
                        session = await Xendit.CancelSessionAsync(secretKey, order.SessionId, stoppingToken);
                    if (session.Status == "COMPLETED" && session.PaymentId is not null)
                    {
                        using var connection = Db.Open();
                        if (!PaymentSettlement.ApplyPaidPayment(connection, order.Reference, order.SessionId,
                                session.PaymentId, session.AmountCents, 0, "xendit"))
                            logger.LogError("Could not reconcile paid Xendit order {Reference}.", order.Reference);
                    }
                    else if (session.Status is "EXPIRED" or "CANCELED")
                    {
                        using var connection = Db.Open();
                        if (!PaymentSettlement.CancelExpiredOrder(connection, order.OrderId))
                            logger.LogWarning("Expired Xendit order {Reference} could not be released from inventory.", order.Reference);
                    }
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                {
                    logger.LogWarning(exception, "Xendit cleanup failed for stale order {Reference}; it will be retried.", order.Reference);
                }
                catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
                {
                    logger.LogWarning(exception, "Database was busy while releasing stale Xendit order {Reference}; it will be retried.", order.Reference);
                }
            }
        }
    }
}

public static class PaymentSettings
{
    public static string Provider =>
        Environment.GetEnvironmentVariable("PAYMENT_PROVIDER")?.Trim().ToLowerInvariant() is { Length: > 0 } provider
            ? provider
            : "xendit";

    public static bool IsDemoMode => Provider == "demo";
}

public static class PayMongo
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly Uri ApiBase = new("https://api.paymongo.com/v2/");
    public static string Mode => Environment.GetEnvironmentVariable("PAYMONGO_MODE")?.Trim().ToLowerInvariant() is { Length: > 0 } mode ? mode : "demo";
    public static bool IsDemoMode => Mode == "demo";
    public static bool IsLiveMode => Mode == "live";

    public static string? GetSecretKey()
    {
        if (Mode is not ("sandbox" or "live")) return null;
        var key = Environment.GetEnvironmentVariable("PAYMONGO_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(key)) return null;
        return IsLiveMode
            ? key.StartsWith("sk_live_", StringComparison.Ordinal) ? key : null
            : key.StartsWith("sk_test_", StringComparison.Ordinal) ? key : null;
    }

    public static async Task<PayMongoCheckout> CreateCheckoutSessionAsync(
        string secretKey, string method, string reference, IReadOnlyList<PayMongoLineItem> lines,
        string successUrl, string cancelUrl, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            data = new
            {
                attributes = new
                {
                    line_items = lines.Select(line => new
                    {
                        currency = "PHP",
                        amount = line.Amount,
                        quantity = line.Quantity,
                        name = line.Name
                    }),
                    payment_method_types = new[] { method },
                    pass_on_fees = false,
                    reference_number = reference,
                    success_url = successUrl,
                    cancel_url = cancelUrl
                }
            }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ApiBase, "checkout_sessions"))
        {
            Content = new ByteArrayContent(payload)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        AddAuthentication(request, secretKey);
        using var response = await Client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"PayMongo checkout creation returned {(int)response.StatusCode}.");
        using var document = JsonDocument.Parse(responseBody);
        var attributes = document.RootElement.GetProperty("data").GetProperty("attributes");
        var sessionId = document.RootElement.GetProperty("data").GetProperty("id").GetString();
        var checkoutUrl = attributes.GetProperty("checkout_url").GetString();
        if (string.IsNullOrWhiteSpace(sessionId) || !Uri.TryCreate(checkoutUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !(uri.Host.Equals("paymongo.com", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.EndsWith(".paymongo.com", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("PayMongo returned an invalid checkout session.");
        return new PayMongoCheckout(sessionId, uri.ToString());
    }

    public static async Task<PayMongoPaidPayment?> GetPaidSessionAsync(string secretKey, string sessionId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, "checkout_sessions/" + Uri.EscapeDataString(sessionId)));
        AddAuthentication(request, secretKey);
        using var response = await Client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"PayMongo session verification returned {(int)response.StatusCode}.");
        using var document = JsonDocument.Parse(responseBody);
        var attributes = document.RootElement.GetProperty("data").GetProperty("attributes");
        if (!attributes.TryGetProperty("payments", out var payments) || payments.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var payment in payments.EnumerateArray())
        {
            if (!payment.TryGetProperty("attributes", out var paymentAttributes) ||
                !paymentAttributes.TryGetProperty("status", out var status) || status.GetString() != "paid" ||
                !paymentAttributes.TryGetProperty("amount", out var amount) || !amount.TryGetInt64(out var amountCents) ||
                !paymentAttributes.TryGetProperty("currency", out var currency) || currency.GetString() != "PHP")
                continue;
            var feeCents = paymentAttributes.TryGetProperty("fee", out var fee) && fee.TryGetInt64(out var parsedFee) ? parsedFee : 0L;
            return new PayMongoPaidPayment(payment.GetProperty("id").GetString() ?? "", amountCents, feeCents);
        }
        return null;
    }

    public static async Task ExpireCheckoutSessionAsync(string secretKey, string sessionId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ApiBase, "checkout_sessions/" + Uri.EscapeDataString(sessionId) + "/expire"));
        AddAuthentication(request, secretKey);
        using var response = await Client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"PayMongo session expiration returned {(int)response.StatusCode}.");
    }

    public static async Task<string> GetCheckoutSessionStatusAsync(string secretKey, string sessionId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, "checkout_sessions/" + Uri.EscapeDataString(sessionId)));
        AddAuthentication(request, secretKey);
        using var response = await Client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"PayMongo session status returned {(int)response.StatusCode}.");
        using var document = JsonDocument.Parse(responseBody);
        return document.RootElement.GetProperty("data").GetProperty("attributes").GetProperty("status").GetString()
            ?? throw new InvalidOperationException("PayMongo returned a session without a status.");
    }

    public static bool VerifyWebhookSignature(byte[] payload, string signatureHeader, string secret, bool liveMode)
    {
        var wantedName = liveMode ? "li" : "te";
        var signature = signatureHeader.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2, StringSplitOptions.TrimEntries))
            .FirstOrDefault(parts => parts.Length == 2 && parts[0] == wantedName);
        if (signature is null)
            return false;
        byte[] supplied;
        try { supplied = Convert.FromHexString(signature[1]); }
        catch (FormatException) { return false; }
        if (supplied.Length != 32) return false;
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return CryptographicOperations.FixedTimeEquals(expected, supplied);
    }

    private static void AddAuthentication(HttpRequestMessage request, string secretKey)
    {
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(secretKey + ":"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }
}

public sealed record XenditCheckout(string SessionId, string CheckoutUrl);
public sealed record XenditSessionState(string SessionId, string ReferenceId, string Status, string Currency, long AmountCents, string? PaymentId);

public static class Xendit
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly Uri ApiBase = new("https://api.xendit.co/");
    public static string Mode => Environment.GetEnvironmentVariable("XENDIT_MODE")?.Trim().ToLowerInvariant() is { Length: > 0 } mode ? mode : "test";
    public static bool IsTestMode => Mode == "test";

    public static string? GetSecretKey()
    {
        if (!IsTestMode) return null;
        var key = Environment.GetEnvironmentVariable("XENDIT_SECRET_KEY");
        return !string.IsNullOrWhiteSpace(key) && key.StartsWith("xnd_development_", StringComparison.Ordinal)
            ? key
            : null;
    }

    public static async Task<XenditCheckout> CreatePaymentSessionAsync(
        string secretKey, string method, string reference, long amountCents, string customerName,
        string? email, string successUrl, string cancelUrl, CancellationToken cancellationToken)
    {
        var channel = method switch
        {
            "card" => "CARDS",
            "gcash" => "GCASH",
            _ => throw new ArgumentOutOfRangeException(nameof(method), "Unsupported Xendit payment method.")
        };
        if (!IsHttpsUrl(successUrl) || !IsHttpsUrl(cancelUrl))
            throw new InvalidOperationException("Xendit return URLs must use HTTPS.");

        var nameParts = customerName.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => new string(part.Where(char.IsLetterOrDigit).ToArray()))
            .Where(part => part.Length > 0)
            .ToArray();
        if (nameParts.Length == 0) nameParts = ["Collector"];
        var individualDetail = new Dictionary<string, object?> { ["given_names"] = nameParts[0] };
        if (nameParts.Length > 1)
            individualDetail["surname"] = string.Concat(nameParts.Skip(1));
        var customer = new Dictionary<string, object?>
        {
            ["reference_id"] = "solsticecustomer" + reference.Replace("-", ""),
            ["type"] = "INDIVIDUAL",
            ["individual_detail"] = individualDetail
        };
        if (!string.IsNullOrWhiteSpace(email) && email.Length <= 50)
            customer["email"] = email;

        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            reference_id = reference,
            session_type = "PAY",
            mode = "PAYMENT_LINK",
            amount = amountCents / 100m,
            currency = "PHP",
            country = "PH",
            customer,
            capture_method = "AUTOMATIC",
            allowed_payment_channels = new[] { channel },
            locale = "en",
            description = "Solstice Art Hub order " + reference,
            success_return_url = successUrl,
            cancel_return_url = cancelUrl
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ApiBase, "sessions"))
        {
            Content = new ByteArrayContent(payload)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        AddAuthentication(request, secretKey);
        using var response = await Client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Xendit session creation returned {(int)response.StatusCode}: {responseBody}");
        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        var sessionId = RequiredString(root, "payment_session_id");
        var returnedReference = RequiredString(root, "reference_id");
        var status = RequiredString(root, "status");
        var currency = RequiredString(root, "currency");
        var amount = ReadAmountCents(root);
        var checkoutUrl = RequiredString(root, "payment_link_url");
        if (returnedReference != reference || status != "ACTIVE" || currency != "PHP" || amount != amountCents ||
            !IsAllowedCheckoutUrl(checkoutUrl))
            throw new InvalidOperationException("Xendit returned an invalid checkout session.");
        return new XenditCheckout(sessionId, checkoutUrl);
    }

    public static async Task<XenditSessionState> GetSessionAsync(string secretKey, string sessionId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(ApiBase, "sessions/" + Uri.EscapeDataString(sessionId)));
        AddAuthentication(request, secretKey);
        using var response = await Client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Xendit session status returned {(int)response.StatusCode}: {responseBody}");
        using var document = JsonDocument.Parse(responseBody);
        var session = ParseSession(document.RootElement);
        if (session.SessionId != sessionId || session.Currency != "PHP")
            throw new InvalidOperationException("Xendit returned a session that did not match the requested checkout.");
        return session;
    }

    public static async Task<XenditSessionState> CancelSessionAsync(string secretKey, string sessionId, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(ApiBase, "sessions/" + Uri.EscapeDataString(sessionId) + "/cancel"));
        AddAuthentication(request, secretKey);
        using var response = await Client.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Xendit session cancellation returned {(int)response.StatusCode}: {responseBody}");
        using var document = JsonDocument.Parse(responseBody);
        var session = ParseSession(document.RootElement);
        if (session.SessionId != sessionId || session.Currency != "PHP")
            throw new InvalidOperationException("Xendit returned a session that did not match the requested checkout.");
        return session;
    }

    public static bool VerifyCallbackToken(string supplied, string expected)
    {
        var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        return suppliedBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(suppliedBytes, expectedBytes);
    }

    private static XenditSessionState ParseSession(JsonElement root)
    {
        if (RequiredString(root, "session_type") != "PAY")
            throw new InvalidOperationException("Xendit returned a non-payment session.");
        var status = RequiredString(root, "status");
        if (status is not ("ACTIVE" or "COMPLETED" or "EXPIRED" or "CANCELED"))
            throw new InvalidOperationException("Xendit returned an unknown session status.");
        var sessionId = RequiredString(root, "payment_session_id");
        var reference = RequiredString(root, "reference_id");
        var currency = RequiredString(root, "currency");
        var amountCents = ReadAmountCents(root);
        var paymentId = root.TryGetProperty("payment_id", out var paymentElement) &&
            paymentElement.ValueKind == JsonValueKind.String
                ? paymentElement.GetString()
                : null;
        return new XenditSessionState(sessionId, reference, status, currency, amountCents, paymentId);
    }

    private static long ReadAmountCents(JsonElement root)
    {
        if (!root.TryGetProperty("amount", out var amountElement) || !amountElement.TryGetDecimal(out var amount) || amount < 0)
            throw new InvalidOperationException("Xendit returned a session without a valid amount.");
        return decimal.ToInt64(decimal.Round(amount * 100m, 0, MidpointRounding.AwayFromZero));
    }

    private static string RequiredString(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidOperationException($"Xendit returned a session without {property}.");
        return value.GetString()!;
    }

    private static bool IsAllowedCheckoutUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return false;
        return uri.Host.Equals("xendit.co", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".xendit.co", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("dev.xen.to", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".xen.to", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHttpsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && 
        (uri.Scheme == Uri.UriSchemeHttps || 
         (uri.Host == "localhost" || uri.Host == "127.0.0.1" || uri.Host == "::1") && uri.Scheme == Uri.UriSchemeHttp);

    private static void AddAuthentication(HttpRequestMessage request, string secretKey)
    {
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(secretKey + ":"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }
}

public static class Db
{
    public static string ConnectionString { get; set; } = "";
    public const string ArtworkSelect = """
        SELECT a.id, a.title, a.category, a.medium, a.description, a.price, a.image_url,
               a.edition_size, a.stock, a.status, a.artist_id, u.name AS artist_name,
               u.avatar_url AS artist_avatar
        FROM artworks a JOIN users u ON u.id = a.artist_id
        """;
    public static SqliteConnection Open()
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        return connection;
    }
    public static void Initialize(string schemaPath)
    {
        if (!File.Exists(schemaPath)) throw new FileNotFoundException("The SQLite schema file was not found.", schemaPath);
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = File.ReadAllText(schemaPath);
        command.ExecuteNonQuery();

        using (var columns = connection.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(payment_transactions)";
            using var reader = columns.ExecuteReader();
            var hasDemoFlag = false;
            var hasTestFlag = false;
            var hasStockDeducted = false;
            while (reader.Read())
            {
                if (reader.GetString(1) == "is_demo") hasDemoFlag = true;
                if (reader.GetString(1) == "is_test") hasTestFlag = true;
                if (reader.GetString(1) == "stock_deducted") hasStockDeducted = true;
            }
            reader.Close();
            if (!hasDemoFlag)
            {
                using var migrate = connection.CreateCommand();
                migrate.CommandText = "ALTER TABLE payment_transactions ADD COLUMN is_demo INTEGER NOT NULL DEFAULT 0 CHECK (is_demo IN (0, 1))";
                migrate.ExecuteNonQuery();
            }
            if (!hasTestFlag)
            {
                using var migrate = connection.CreateCommand();
                migrate.CommandText = "ALTER TABLE payment_transactions ADD COLUMN is_test INTEGER NOT NULL DEFAULT 0 CHECK (is_test IN (0, 1))";
                migrate.ExecuteNonQuery();
            }
            if (!hasStockDeducted)
            {
                using var transaction = connection.BeginTransaction();
                using var migrate = connection.CreateCommand();
                migrate.Transaction = transaction;
                migrate.CommandText = """
                    ALTER TABLE payment_transactions ADD COLUMN stock_deducted INTEGER NOT NULL DEFAULT 0 CHECK (stock_deducted IN (0, 1));
                    UPDATE payment_transactions SET stock_deducted=1
                    WHERE is_demo=0 AND is_test=0 AND status IN ('pending', 'paid');
                    UPDATE artworks
                    SET stock=MAX(0, stock - (
                        SELECT COALESCE(SUM(oi.quantity), 0)
                        FROM order_items oi
                        JOIN payment_transactions p ON p.order_id=oi.order_id
                        WHERE oi.artwork_id=artworks.id AND p.is_demo=0 AND p.is_test=1
                          AND p.status='paid' AND p.stock_deducted=0
                    ))
                    WHERE EXISTS (
                        SELECT 1
                        FROM order_items oi
                        JOIN payment_transactions p ON p.order_id=oi.order_id
                        WHERE oi.artwork_id=artworks.id AND p.is_demo=0 AND p.is_test=1
                          AND p.status='paid' AND p.stock_deducted=0
                    );
                    UPDATE payment_transactions SET stock_deducted=1
                    WHERE is_demo=0 AND is_test=1 AND status='paid'
                    """;
                migrate.ExecuteNonQuery();
                transaction.Commit();
            }
        }

        using (var columns = connection.CreateCommand())
        {
            columns.CommandText = "PRAGMA table_info(commissions)";
            using var reader = columns.ExecuteReader();
            var hasCollectorMessage = false;
            while (reader.Read())
            {
                if (reader.GetString(1) == "collector_message") hasCollectorMessage = true;
            }
            reader.Close();
            if (!hasCollectorMessage)
            {
                using var migrate = connection.CreateCommand();
                migrate.CommandText = "ALTER TABLE commissions ADD COLUMN collector_message TEXT";
                migrate.ExecuteNonQuery();
            }
        }

        using (var definitionCommand = connection.CreateCommand())
        {
            definitionCommand.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='payment_transactions'";
            var definition = Convert.ToString(definitionCommand.ExecuteScalar()) ?? "";
            if (!definition.Contains("'xendit'", StringComparison.OrdinalIgnoreCase) ||
                !definition.Contains("'demo'", StringComparison.OrdinalIgnoreCase))
            {
                using var transaction = connection.BeginTransaction();
                using var migrate = connection.CreateCommand();
                migrate.Transaction = transaction;
                migrate.CommandText = """
                    CREATE TABLE payment_transactions_v2 (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        order_id INTEGER NOT NULL UNIQUE,
                        provider TEXT NOT NULL CHECK (provider IN ('paymongo', 'xendit', 'demo')),
                        payment_method TEXT NOT NULL CHECK (payment_method IN ('card', 'gcash', 'xendit')),
                        reference_number TEXT NOT NULL UNIQUE,
                        checkout_session_id TEXT NOT NULL UNIQUE,
                        payment_id TEXT,
                        status TEXT NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'paid', 'expired')),
                        is_demo INTEGER NOT NULL DEFAULT 0 CHECK (is_demo IN (0, 1)),
                        is_test INTEGER NOT NULL DEFAULT 0 CHECK (is_test IN (0, 1)),
                        stock_deducted INTEGER NOT NULL DEFAULT 0 CHECK (stock_deducted IN (0, 1)),
                        provider_fee_cents INTEGER NOT NULL DEFAULT 0 CHECK (provider_fee_cents >= 0),
                        created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                        paid_at TEXT,
                        FOREIGN KEY (order_id) REFERENCES orders(id) ON DELETE CASCADE
                    );
                    INSERT INTO payment_transactions_v2
                        (id, order_id, provider, payment_method, reference_number, checkout_session_id,
                         payment_id, status, is_demo, is_test, stock_deducted, provider_fee_cents, created_at, paid_at)
                    SELECT id, order_id, provider, payment_method, reference_number, checkout_session_id,
                           payment_id, status, is_demo, is_test, stock_deducted, provider_fee_cents, created_at, paid_at
                    FROM payment_transactions;
                    DROP TABLE payment_transactions;
                    ALTER TABLE payment_transactions_v2 RENAME TO payment_transactions;
                    """;
                migrate.ExecuteNonQuery();
                transaction.Commit();
            }
        }

        using var extendSessions = connection.CreateCommand();
        extendSessions.CommandText = """
            UPDATE sessions SET expires_at=$expires
            WHERE expires_at > $now AND expires_at < $expires
            """;
        extendSessions.Parameters.AddWithValue("$expires", DateTimeOffset.MaxValue.ToUnixTimeSeconds());
        extendSessions.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        extendSessions.ExecuteNonQuery();
    }
    public static User? CurrentUser(HttpContext context)
    {
        var token = BearerToken(context);
        if (token is null) return null;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT u.id,u.role,u.name,u.email,u.avatar_url,u.bio,u.location
            FROM sessions s JOIN users u ON u.id=s.user_id
            WHERE s.token_hash=$hash AND s.expires_at>$now AND u.is_demo=0
            """;
        command.Parameters.AddWithValue("$hash", HashToken(token));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new User(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            NullableString(reader, 4), NullableString(reader, 5), NullableString(reader, 6));
    }
    public static User? GetUser(SqliteConnection connection, int id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id,role,name,email,avatar_url,bio,location FROM users WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new User(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
            NullableString(reader, 4), NullableString(reader, 5), NullableString(reader, 6));
    }
    public static string? BearerToken(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorization["Bearer ".Length..].Trim()
            : null;
    }
    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    public static object ArtworkObject(SqliteDataReader reader, bool includeArtist = false)
    {
        var item = new
        {
            id = reader.GetInt32(0),
            title = reader.GetString(1),
            category = reader.GetString(2),
            medium = NullableString(reader, 3),
            description = NullableString(reader, 4),
            price = reader.GetDouble(5),
            imageUrl = reader.GetString(6),
            editionSize = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7),
            stock = reader.GetInt32(8),
            status = reader.GetString(9),
            artistId = reader.GetInt32(10),
            artistName = reader.GetString(11),
            artistAvatar = NullableString(reader, 12)
        };
        if (!includeArtist || reader.FieldCount < 15) return item;
        return new
        {
            item.id, item.title, item.category, item.medium, item.description, item.price, item.imageUrl,
            item.editionSize, item.stock, item.status, item.artistId, item.artistName, item.artistAvatar,
            artistBio = NullableString(reader, 13), artistLocation = NullableString(reader, 14)
        };
    }
    public static int ScalarInt(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return Convert.ToInt32(command.ExecuteScalar());
    }
    public static double ScalarDouble(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return Convert.ToDouble(command.ExecuteScalar());
    }
    public static int LastInsertId(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT last_insert_rowid()";
        return Convert.ToInt32(command.ExecuteScalar());
    }
}

public static class Passwords
{
    private const int Iterations = 350_000;
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }
    public static bool Verify(string password, string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded)) return false;
        var parts = encoded.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" ||
            !int.TryParse(parts[1], out var iterations) || iterations < 100_000 || iterations > 1_000_000)
            return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException) { return false; }
    }
}
