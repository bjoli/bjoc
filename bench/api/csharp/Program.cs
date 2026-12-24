// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at http://mozilla.org/MPL/2.0/.
//
// As a special exception to the Mozilla Public License, version 2.0, if you
// compile your application source code and portions of this software are
// embedded into the generated object code or executable form as a normal
// consequence of the compilation process (such as inline functions,
// templates, generics, or macros), you may redistribute such embedded portions
// in such object code or executable form without complying with the source code
// availability requirements or notice obligations of Section 3 of the MPL 2.0.
//
//
// The C# server of bench/api. README.md has the specification.
//
//     OrdersApi DATABASE PORT READERS

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

var path = args[0];
var port = int.Parse(args[1]);
var writers = new Pool(path, 1);
var readers = new Pool(path, int.Parse(args[2]));

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJson.Default));
var app = builder.Build();

app.MapGet("/orders/{id}", async (string id) =>
{
    if (!int.TryParse(id, out var n)) return Api.Fail(400, "the id is not a number");
    var (ok, order) = await readers.Borrow(db => Queries.OrderById(db, n));
    if (!ok) return Api.Busy();
    return order is null ? Api.Fail(404, "no such order") : Results.Json(order, ApiJson.Default.Order);
});

// Four queries at the same time, each with a connection of its own.
app.MapGet("/customers/{id}/summary", async (string id) =>
{
    if (!int.TryParse(id, out var n)) return Api.Fail(400, "the id is not a number");
    var customer = Task.Run(() => readers.Borrow(db => Queries.CustomerById(db, n)));
    var recent = Task.Run(() => readers.Borrow(db => Queries.RecentOrders(db, n)));
    var totals = Task.Run(() => readers.Borrow(db => Queries.TotalsOf(db, n)));
    var favourites = Task.Run(() => readers.Borrow(db => Queries.Favourites(db, n)));
    await Task.WhenAll(customer, recent, totals, favourites);
    var ((okC, c), (okR, r), (okT, t), (okF, f)) =
        (customer.Result, recent.Result, totals.Result, favourites.Result);
    if (!(okC && okR && okT && okF)) return Api.Busy();
    return c is null
        ? Api.Fail(404, "no such customer")
        : Results.Json(new Summary(c, r!, t!, f!), ApiJson.Default.Summary);
});

app.MapPost("/quote", (HttpRequest req) => Api.WithWanted(req, async w =>
{
    var (ok, (quote, why)) = await readers.Borrow(db => Queries.QuoteFor(db, w));
    if (!ok) return Api.Busy();
    return quote is null ? Api.Fail(400, why!) : Results.Json(quote, ApiJson.Default.Quote);
}));

app.MapPost("/orders", (HttpRequest req) => Api.WithWanted(req, async w =>
{
    var (ok, (placed, why)) = await writers.Borrow(db => Queries.PlaceOrder(db, w));
    if (!ok) return Api.Busy();
    return placed is null
        ? Api.Fail(400, why!)
        : Results.Json(placed, ApiJson.Default.Placed, statusCode: 201);
}));

app.Run();

static class Api
{
    public static IResult Fail(int status, string why) =>
        Results.Json(new Problem(why), ApiJson.Default.Problem, statusCode: status);

    public static IResult Busy() => Fail(503, "no connection within the deadline");

    // Reads and checks the body.
    public static async Task<IResult> WithWanted(HttpRequest req, Func<Wanted, Task<IResult>> work)
    {
        Wanted? w;
        try
        {
            w = await JsonSerializer.DeserializeAsync(req.Body, ApiJson.Default.Wanted);
        }
        catch (JsonException e)
        {
            return Fail(400, e.Message);
        }
        if (w is null) return Fail(400, "expected an object");
        if (w.Lines.Length is 0 or > 20) return Fail(400, "an order has 1 to 20 lines");
        foreach (var l in w.Lines)
            if (l.Quantity is < 1 or > 100) return Fail(400, "a quantity is from 1 to 100");
        return await work(w);
    }
}

sealed class Pool
{
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(1);
    readonly Channel<SqliteConnection> free = Channel.CreateUnbounded<SqliteConnection>();

    public Pool(string path, int size)
    {
        for (var i = 0; i < size; i++)
        {
            var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            foreach (var pragma in new[] { "journal_mode=WAL", "synchronous=NORMAL", "cache_size=-8000" })
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"PRAGMA {pragma}";
                cmd.ExecuteNonQuery();
            }
            free.Writer.TryWrite(db);
        }
    }

    // Runs f with a connection. The bool is false if there is none within the
    // deadline.
    public async Task<(bool, T?)> Borrow<T>(Func<SqliteConnection, T> f)
    {
        if (!free.Reader.TryRead(out var db))
        {
            using var cts = new CancellationTokenSource(Deadline);
            try
            {
                db = await free.Reader.ReadAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return (false, default);
            }
        }
        try
        {
            return (true, f(db));
        }
        finally
        {
            free.Writer.TryWrite(db);
        }
    }
}

static class Queries
{
    static SqliteCommand Command(SqliteConnection db, string text, params ReadOnlySpan<object> values)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = text;
        for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue($"${i + 1}", values[i]);
        return cmd;
    }

    static Customer ReadCustomer(SqliteDataReader r, int at) =>
        new(r.GetInt32(at), r.GetString(at + 1), r.GetString(at + 2), r.GetString(at + 3), r.GetInt32(at + 4));

    public static Customer? CustomerById(SqliteConnection db, int id)
    {
        using var cmd = Command(db, "SELECT id, name, email, city, tier FROM customers WHERE id = $1", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadCustomer(r, 0) : null;
    }

    static List<OrderLine> OrderLines(SqliteConnection db, int order)
    {
        using var cmd = Command(db,
            "SELECT l.product_id, p.sku, p.name, l.quantity, l.unit_cents " +
            "FROM order_lines l JOIN products p ON p.id = l.product_id " +
            "WHERE l.order_id = $1 ORDER BY l.line_no", order);
        using var r = cmd.ExecuteReader();
        var lines = new List<OrderLine>();
        while (r.Read())
        {
            var quantity = r.GetInt32(3);
            var unit = r.GetInt64(4);
            lines.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), quantity, unit, quantity * unit));
        }
        return lines;
    }

    public static Order? OrderById(SqliteConnection db, int id)
    {
        using var cmd = Command(db,
            "SELECT o.id AS order_id, o.created_at, o.status, c.id, c.name, c.email, c.city, c.tier " +
            "FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.id = $1", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var lines = OrderLines(db, id);
        long total = 0;
        foreach (var l in lines) total += l.LineCents;
        return new(r.GetInt32(0), r.GetString(1), r.GetString(2), ReadCustomer(r, 3), lines, total);
    }

    // The discount in percent.
    static long TierDiscount(int tier) => tier switch { 0 => 0, 1 => 3, 2 => 5, _ => 10 };

    static QuoteLine? PricedLine(SqliteConnection db, WantedLine l)
    {
        using var cmd = Command(db, "SELECT name, price_cents FROM products WHERE id = $1", l.Product);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var price = r.GetInt64(1);
        return new(l.Product, r.GetString(0), l.Quantity, price, l.Quantity * price);
    }

    public static (Quote?, string?) QuoteFor(SqliteConnection db, Wanted w)
    {
        int tier;
        using (var cmd = Command(db, "SELECT tier FROM customers WHERE id = $1", w.Customer))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return (null, $"no customer {w.Customer}");
            tier = r.GetInt32(0);
        }
        var lines = new List<QuoteLine>(w.Lines.Length);
        long subtotal = 0;
        foreach (var l in w.Lines)
        {
            if (PricedLine(db, l) is not { } line) return (null, $"no product {l.Product}");
            lines.Add(line);
            subtotal += line.LineCents;
        }
        var discount = subtotal * TierDiscount(tier) / 100;
        return (new(w.Customer, lines, subtotal, discount, subtotal - discount), null);
    }

    static void Run(SqliteConnection db, string text)
    {
        using var cmd = Command(db, text);
        cmd.ExecuteNonQuery();
    }

    // Stores the order in one transaction.
    public static (Placed?, string?) PlaceOrder(SqliteConnection db, Wanted w)
    {
        Run(db, "BEGIN");
        try
        {
            var (quote, why) = QuoteFor(db, w);
            if (quote is null)
            {
                Run(db, "ROLLBACK");
                return (null, why);
            }
            int id;
            using (var cmd = Command(db,
                "INSERT INTO orders (customer_id, created_at, status) " +
                "VALUES ($1, '2026-12-01T12:00:00Z', 'new') RETURNING id", w.Customer))
            using (var r = cmd.ExecuteReader())
            {
                r.Read();
                id = r.GetInt32(0);
            }
            var n = 1;
            foreach (var l in quote.Lines)
            {
                using var cmd = Command(db,
                    "INSERT INTO order_lines (order_id, line_no, product_id, quantity, unit_cents) " +
                    "VALUES ($1, $2, $3, $4, $5)", id, n++, l.Product, l.Quantity, l.UnitCents);
                cmd.ExecuteNonQuery();
            }
            Run(db, "COMMIT");
            return (new(id, quote.TotalCents), null);
        }
        catch
        {
            Run(db, "ROLLBACK");
            throw;
        }
    }

    public static List<RecentOrder> RecentOrders(SqliteConnection db, int customer)
    {
        using var cmd = Command(db,
            "SELECT o.id, o.created_at, o.status, " +
            "(SELECT SUM(l.quantity * l.unit_cents) FROM order_lines l WHERE l.order_id = o.id) AS total " +
            "FROM orders o WHERE o.customer_id = $1 ORDER BY o.id DESC LIMIT 5", customer);
        using var r = cmd.ExecuteReader();
        var recent = new List<RecentOrder>();
        while (r.Read()) recent.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));
        return recent;
    }

    public static Totals TotalsOf(SqliteConnection db, int customer)
    {
        using var cmd = Command(db,
            "SELECT COUNT(DISTINCT o.id) AS orders, COALESCE(SUM(l.quantity * l.unit_cents), 0) AS spent " +
            "FROM orders o JOIN order_lines l ON l.order_id = o.id WHERE o.customer_id = $1", customer);
        using var r = cmd.ExecuteReader();
        r.Read();
        return new(r.GetInt32(0), r.GetInt64(1));
    }

    public static List<Favourite> Favourites(SqliteConnection db, int customer)
    {
        using var cmd = Command(db,
            "SELECT p.id, p.name, SUM(l.quantity) AS quantity " +
            "FROM orders o JOIN order_lines l ON l.order_id = o.id " +
            "JOIN products p ON p.id = l.product_id " +
            "WHERE o.customer_id = $1 GROUP BY p.id ORDER BY quantity DESC, p.id LIMIT 3", customer);
        using var r = cmd.ExecuteReader();
        var top = new List<Favourite>();
        while (r.Read()) top.Add(new(r.GetInt32(0), r.GetString(1), r.GetInt32(2)));
        return top;
    }
}

record Customer(int Id, string Name, string Email, string City, int Tier);
record OrderLine(int Product, string Sku, string Name, int Quantity, long UnitCents, long LineCents);
record Order(int Id, string Created, string Status, Customer Customer, List<OrderLine> Lines, long TotalCents);
record WantedLine([property: JsonRequired] int Product, [property: JsonRequired] int Quantity);
record Wanted([property: JsonRequired] int Customer, [property: JsonRequired] WantedLine[] Lines);
record QuoteLine(int Product, string Name, int Quantity, long UnitCents, long LineCents);
record Quote(int Customer, List<QuoteLine> Lines, long SubtotalCents, long DiscountCents, long TotalCents);
record Placed(int Id, long TotalCents);
record RecentOrder(int Id, string Created, string Status, long TotalCents);
record Totals(int Orders, long SpentCents);
record Favourite(int Product, string Name, int Quantity);
record Summary(Customer Customer, List<RecentOrder> Recent, Totals Totals, List<Favourite> Favourites);
record Problem(string Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(Wanted))]
[JsonSerializable(typeof(Quote))]
[JsonSerializable(typeof(Placed))]
[JsonSerializable(typeof(Summary))]
[JsonSerializable(typeof(Problem))]
partial class ApiJson : JsonSerializerContext;
