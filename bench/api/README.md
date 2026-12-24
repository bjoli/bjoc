# A JSON API over SQLite

The same small backend in Bjolang, C# and Go, loaded at fixed request rates.
Unlike `bench/service` and `bench/nack`, most of a request's time goes to HTTP,
JSON and SQL.

    bench/api/drive.py --build     # build the servers and the load generator
    bench/api/drive.py --check     # compare the replies of the servers
    bench/api/drive.py             # measure

It needs Go with cgo (a C compiler), the .NET SDK and Python 3. The first build
downloads the packages.

## Endpoints

| Share | Request | Work |
|---|---|---|
| 50% | `GET /orders/:id` | The order with its customer, then its lines with their products: 2 queries on one connection. 1% ask for an order that does not exist, and get a 404. |
| 25% | `POST /quote` | Reads and checks a list of 1 to 5 products, and prices it with the customer's discount: 1 query, and 1 more per line. |
| 20% | `GET /customers/:id/summary` | The customer, the last 5 orders, the totals and the 3 most bought products: 4 queries at the same time, each on a connection of its own. |
| 5% | `POST /orders` | Checks and prices as `/quote` does, then stores the order in one transaction on the only writing connection. |

A body that is not of the right shape, a quantity outside 1 to 100, more than
20 lines, and an unknown customer or product are answered 400. Every wait for
a connection has a deadline of one second, after which the answer is 503.

`data.py` makes the database: 10,000 customers, 1,000 products and 100,000
orders, from a fixed seed. Orders are placed by customers that are never read,
so what the reads return does not depend on the writes.

## What is the same

- The SQL, the pragmas (WAL, `synchronous=NORMAL`, 8 MB of cache), and the
  number of connections: 8 that read and 1 that writes.
- Every query is prepared again each time. This is what `bjosqlite` does, and
  what a plain `Query` or `CreateCommand` does in Go and C#.
- A query runs on the thread that asked for it.
- The connection pool is a queue of free connections: an inbox in Bjolang, a
  `Channel` in C#, and a buffered channel in Go.
- Bjolang and C# use the same web server (Kestrel), the same SQLite library
  (Microsoft.Data.Sqlite 10.0.12) and the same GC settings.

## What is not the same

- Go uses another SQLite build, from `mattn/go-sqlite3`, called through cgo.
- C# makes its JSON code at compile time, with `JsonSerializerContext`. Bjolang
  builds a tree of the JSON and then writes it. Go uses `encoding/json`.
- Bjolang reads a result as a list of rows whose fields are looked up by name.
  C# and Go read the columns by position.
- Go runs twice, the second time with as much memory as the .NET servers took.

## The pool fiber

`--only bjolang-fiber` runs the Bjolang server with another pool: a fiber that
owns the connections and hands them out through `with-nack`, as in
`bench/nack`. A send runs a waiting receiver inline, on the sender's stack, so
the pool's fiber can run the queries of the clients that it hands connections
to. The scheduler's time limit on inline resumes keeps that short: without it,
this server did not keep up with 15,000 requests/s.

## The load

`load/` sends the requests at the times of a Poisson process, over 256
connections. A request that waits for its connection is timed from when it was
due, so a stall in the server shows in every request behind it. The server has
CPUs 0-11 and the load 12-23, and each run has a new server and a fresh copy of
the database in memory.
