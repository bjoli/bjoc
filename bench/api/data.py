#!/usr/bin/env python3
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at http://mozilla.org/MPL/2.0/.
#
# As a special exception to the Mozilla Public License, version 2.0, if you
# compile your application source code and portions of this software are
# embedded into the generated object code or executable form as a normal
# consequence of the compilation process (such as inline functions,
# templates, generics, or macros), you may redistribute such embedded portions
# in such object code or executable form without complying with the source code
# availability requirements or notice obligations of Section 3 of the MPL 2.0.
#

"""The database of bench/api: customers, products, orders and order lines.

The same seed gives the same rows. `make(path)` writes the file in WAL mode.
"""
import random, sqlite3

CUSTOMERS, PRODUCTS, ORDERS = 10_000, 1_000, 100_000

SCHEMA = """
CREATE TABLE customers (
  id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NOT NULL,
  city TEXT NOT NULL, tier INTEGER NOT NULL);
CREATE TABLE products (
  id INTEGER PRIMARY KEY, sku TEXT NOT NULL, name TEXT NOT NULL,
  price_cents INTEGER NOT NULL);
CREATE TABLE orders (
  id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers (id),
  created_at TEXT NOT NULL, status TEXT NOT NULL);
CREATE TABLE order_lines (
  order_id INTEGER NOT NULL REFERENCES orders (id), line_no INTEGER NOT NULL,
  product_id INTEGER NOT NULL REFERENCES products (id),
  quantity INTEGER NOT NULL, unit_cents INTEGER NOT NULL,
  PRIMARY KEY (order_id, line_no)) WITHOUT ROWID;
"""
FIRST = "Ada Alan Barbara Dennis Edsger Frances Grace John Ken Linus Margaret Niklaus Robin Tony".split()
LAST = "Allen Dijkstra Hamilton Hoare Hopper Knuth Liskov Lovelace McCarthy Milner Ritchie Turing Wirth".split()
CITY = ["Göteborg", "Malmö", "Oslo", "København", "Helsinki", "Edinburgh", "Zürich", "Boston"]
WHAT = "bolt bracket cable clamp hinge knob lamp latch lens pulley screw spring switch valve".split()
HOW = "brass black copper heavy light long short small steel wide".split()


def make(path):
    r = random.Random(1)
    db = sqlite3.connect(path)
    db.execute("PRAGMA journal_mode=WAL")
    db.executescript(SCHEMA)
    customers = []
    for i in range(1, CUSTOMERS + 1):
        first, last = r.choice(FIRST), r.choice(LAST)
        customers.append((i, f"{first} {last}", f"{first}.{last}.{i}@example.com".lower(),
                          r.choice(CITY), r.choice((0, 0, 0, 1, 1, 2, 3))))
    price = [0] + [r.randint(50, 50_000) for _ in range(PRODUCTS)]
    products = [(i, f"SKU-{i:05}", f"{r.choice(HOW)} {r.choice(WHAT)} {i}", price[i])
                for i in range(1, PRODUCTS + 1)]
    orders, lines = [], []
    for i in range(1, ORDERS + 1):
        orders.append((i, r.randint(1, CUSTOMERS),
                       f"2026-{r.randint(1, 11):02}-{r.randint(1, 28):02}T{r.randint(0, 23):02}:{r.randint(0, 59):02}:00Z",
                       r.choice(("new", "paid", "shipped", "shipped"))))
        for n in range(1, r.randint(1, 5) + 1):
            p = r.randint(1, PRODUCTS)
            lines.append((i, n, p, r.randint(1, 10), price[p]))
    db.executemany("INSERT INTO customers VALUES (?, ?, ?, ?, ?)", customers)
    db.executemany("INSERT INTO products VALUES (?, ?, ?, ?)", products)
    db.executemany("INSERT INTO orders VALUES (?, ?, ?, ?)", orders)
    db.executemany("INSERT INTO order_lines VALUES (?, ?, ?, ?, ?)", lines)
    db.execute("CREATE INDEX orders_by_customer ON orders (customer_id, id)")
    db.commit()
    db.execute("PRAGMA wal_checkpoint(TRUNCATE)")
    db.close()
