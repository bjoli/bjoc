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
// The Go server of bench/api. README.md has the specification.
//
//	orders-api DATABASE PORT READERS
package main

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net/http"
	"os"
	"strconv"
	"sync"
	"time"

	_ "github.com/mattn/go-sqlite3"
)

const deadline = time.Second

type Customer struct {
	ID    int    `json:"id"`
	Name  string `json:"name"`
	Email string `json:"email"`
	City  string `json:"city"`
	Tier  int    `json:"tier"`
}

type OrderLine struct {
	Product   int    `json:"product"`
	SKU       string `json:"sku"`
	Name      string `json:"name"`
	Quantity  int    `json:"quantity"`
	UnitCents int64  `json:"unit_cents"`
	LineCents int64  `json:"line_cents"`
}

type Order struct {
	ID         int         `json:"id"`
	Created    string      `json:"created"`
	Status     string      `json:"status"`
	Customer   Customer    `json:"customer"`
	Lines      []OrderLine `json:"lines"`
	TotalCents int64       `json:"total_cents"`
}

type Wanted struct {
	Customer *int `json:"customer"`
	Lines    []struct {
		Product  *int `json:"product"`
		Quantity *int `json:"quantity"`
	} `json:"lines"`
}

type QuoteLine struct {
	Product   int    `json:"product"`
	Name      string `json:"name"`
	Quantity  int    `json:"quantity"`
	UnitCents int64  `json:"unit_cents"`
	LineCents int64  `json:"line_cents"`
}

type Quote struct {
	Customer      int         `json:"customer"`
	Lines         []QuoteLine `json:"lines"`
	SubtotalCents int64       `json:"subtotal_cents"`
	DiscountCents int64       `json:"discount_cents"`
	TotalCents    int64       `json:"total_cents"`
}

type Placed struct {
	ID         int   `json:"id"`
	TotalCents int64 `json:"total_cents"`
}

type RecentOrder struct {
	ID         int    `json:"id"`
	Created    string `json:"created"`
	Status     string `json:"status"`
	TotalCents int64  `json:"total_cents"`
}

type Totals struct {
	Orders     int   `json:"orders"`
	SpentCents int64 `json:"spent_cents"`
}

type Favourite struct {
	Product  int    `json:"product"`
	Name     string `json:"name"`
	Quantity int    `json:"quantity"`
}

type Summary struct {
	Customer   *Customer     `json:"customer"`
	Recent     []RecentOrder `json:"recent"`
	Totals     Totals        `json:"totals"`
	Favourites []Favourite   `json:"favourites"`
}

type Problem struct {
	Error string `json:"error"`
}

// refusal is an error that is the client's: it is answered 400.
type refusal string

func (r refusal) Error() string { return string(r) }

var errBusy = errors.New("no connection within the deadline")

// The queries run without a cancellable context: with one, the driver starts
// a goroutine for every query to interrupt it. The deadline is for the wait
// for a connection, as in the other two servers.
var background = context.Background()

type Pool chan *sql.Conn

func newPool(path string, size int) Pool {
	p := make(Pool, size)
	for range size {
		db, err := sql.Open("sqlite3", "file:"+path+"?_mutex=no")
		check(err)
		conn, err := db.Conn(background)
		check(err)
		for _, pragma := range []string{"journal_mode=WAL", "synchronous=NORMAL", "cache_size=-8000"} {
			_, err := conn.ExecContext(background, "PRAGMA "+pragma)
			check(err)
		}
		p <- conn
	}
	return p
}

// borrow runs f with a connection, or returns errBusy if there is none within
// the deadline.
func borrow[T any](p Pool, f func(*sql.Conn) (T, error)) (T, error) {
	var conn *sql.Conn
	select {
	case conn = <-p:
	default:
		timer := time.NewTimer(deadline)
		defer timer.Stop()
		select {
		case conn = <-p:
		case <-timer.C:
			var none T
			return none, errBusy
		}
	}
	defer func() { p <- conn }()
	return f(conn)
}

func check(err error) {
	if err != nil {
		log.Fatal(err)
	}
}

func customerByID(db *sql.Conn, id int) (*Customer, error) {
	var c Customer
	err := db.QueryRowContext(background,
		"SELECT id, name, email, city, tier FROM customers WHERE id = ?", id).
		Scan(&c.ID, &c.Name, &c.Email, &c.City, &c.Tier)
	if errors.Is(err, sql.ErrNoRows) {
		return nil, nil
	}
	return &c, err
}

func orderLines(db *sql.Conn, order int) ([]OrderLine, error) {
	rows, err := db.QueryContext(background,
		"SELECT l.product_id, p.sku, p.name, l.quantity, l.unit_cents "+
			"FROM order_lines l JOIN products p ON p.id = l.product_id "+
			"WHERE l.order_id = ? ORDER BY l.line_no", order)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	lines := []OrderLine{}
	for rows.Next() {
		var l OrderLine
		if err := rows.Scan(&l.Product, &l.SKU, &l.Name, &l.Quantity, &l.UnitCents); err != nil {
			return nil, err
		}
		l.LineCents = int64(l.Quantity) * l.UnitCents
		lines = append(lines, l)
	}
	return lines, rows.Err()
}

func orderByID(db *sql.Conn, id int) (*Order, error) {
	var o Order
	c := &o.Customer
	err := db.QueryRowContext(background,
		"SELECT o.id AS order_id, o.created_at, o.status, c.id, c.name, c.email, c.city, c.tier "+
			"FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.id = ?", id).
		Scan(&o.ID, &o.Created, &o.Status, &c.ID, &c.Name, &c.Email, &c.City, &c.Tier)
	if errors.Is(err, sql.ErrNoRows) {
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	if o.Lines, err = orderLines(db, id); err != nil {
		return nil, err
	}
	for _, l := range o.Lines {
		o.TotalCents += l.LineCents
	}
	return &o, nil
}

// tierDiscount returns the discount in percent.
func tierDiscount(tier int) int64 {
	switch tier {
	case 0:
		return 0
	case 1:
		return 3
	case 2:
		return 5
	default:
		return 10
	}
}

func quoteFor(db *sql.Conn, w *Wanted) (*Quote, error) {
	q := Quote{Customer: *w.Customer, Lines: make([]QuoteLine, 0, len(w.Lines))}
	var tier int
	err := db.QueryRowContext(background, "SELECT tier FROM customers WHERE id = ?", q.Customer).Scan(&tier)
	if errors.Is(err, sql.ErrNoRows) {
		return nil, refusal(fmt.Sprintf("no customer %d", q.Customer))
	}
	if err != nil {
		return nil, err
	}
	for _, wl := range w.Lines {
		l := QuoteLine{Product: *wl.Product, Quantity: *wl.Quantity}
		err := db.QueryRowContext(background, "SELECT name, price_cents FROM products WHERE id = ?", l.Product).
			Scan(&l.Name, &l.UnitCents)
		if errors.Is(err, sql.ErrNoRows) {
			return nil, refusal(fmt.Sprintf("no product %d", l.Product))
		}
		if err != nil {
			return nil, err
		}
		l.LineCents = int64(l.Quantity) * l.UnitCents
		q.SubtotalCents += l.LineCents
		q.Lines = append(q.Lines, l)
	}
	q.DiscountCents = q.SubtotalCents * tierDiscount(tier) / 100
	q.TotalCents = q.SubtotalCents - q.DiscountCents
	return &q, nil
}

// placeOrder stores the order in one transaction.
func placeOrder(db *sql.Conn, w *Wanted) (*Placed, error) {
	if _, err := db.ExecContext(background, "BEGIN"); err != nil {
		return nil, err
	}
	placed, err := insertOrder(db, w)
	if err != nil {
		db.ExecContext(background, "ROLLBACK")
		return nil, err
	}
	_, err = db.ExecContext(background, "COMMIT")
	return placed, err
}

func insertOrder(db *sql.Conn, w *Wanted) (*Placed, error) {
	q, err := quoteFor(db, w)
	if err != nil {
		return nil, err
	}
	p := Placed{TotalCents: q.TotalCents}
	err = db.QueryRowContext(background,
		"INSERT INTO orders (customer_id, created_at, status) "+
			"VALUES (?, '2026-12-01T12:00:00Z', 'new') RETURNING id", q.Customer).Scan(&p.ID)
	if err != nil {
		return nil, err
	}
	for i, l := range q.Lines {
		_, err := db.ExecContext(background,
			"INSERT INTO order_lines (order_id, line_no, product_id, quantity, unit_cents) "+
				"VALUES (?, ?, ?, ?, ?)", p.ID, i+1, l.Product, l.Quantity, l.UnitCents)
		if err != nil {
			return nil, err
		}
	}
	return &p, nil
}

func recentOrders(db *sql.Conn, customer int) ([]RecentOrder, error) {
	rows, err := db.QueryContext(background,
		"SELECT o.id, o.created_at, o.status, "+
			"(SELECT SUM(l.quantity * l.unit_cents) FROM order_lines l WHERE l.order_id = o.id) AS total "+
			"FROM orders o WHERE o.customer_id = ? ORDER BY o.id DESC LIMIT 5", customer)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	recent := []RecentOrder{}
	for rows.Next() {
		var o RecentOrder
		if err := rows.Scan(&o.ID, &o.Created, &o.Status, &o.TotalCents); err != nil {
			return nil, err
		}
		recent = append(recent, o)
	}
	return recent, rows.Err()
}

func totals(db *sql.Conn, customer int) (Totals, error) {
	var t Totals
	err := db.QueryRowContext(background,
		"SELECT COUNT(DISTINCT o.id) AS orders, COALESCE(SUM(l.quantity * l.unit_cents), 0) AS spent "+
			"FROM orders o JOIN order_lines l ON l.order_id = o.id WHERE o.customer_id = ?", customer).
		Scan(&t.Orders, &t.SpentCents)
	return t, err
}

func favourites(db *sql.Conn, customer int) ([]Favourite, error) {
	rows, err := db.QueryContext(background,
		"SELECT p.id, p.name, SUM(l.quantity) AS quantity "+
			"FROM orders o JOIN order_lines l ON l.order_id = o.id "+
			"JOIN products p ON p.id = l.product_id "+
			"WHERE o.customer_id = ? GROUP BY p.id ORDER BY quantity DESC, p.id LIMIT 3", customer)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	top := []Favourite{}
	for rows.Next() {
		var f Favourite
		if err := rows.Scan(&f.Product, &f.Name, &f.Quantity); err != nil {
			return nil, err
		}
		top = append(top, f)
	}
	return top, rows.Err()
}

func answer(w http.ResponseWriter, status int, value any) {
	body, err := json.Marshal(value)
	if err != nil {
		status, body = 500, []byte(`{"error":"internal"}`)
	}
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.WriteHeader(status)
	w.Write(body)
}

func fail(w http.ResponseWriter, err error) {
	var r refusal
	switch {
	case errors.As(err, &r):
		answer(w, 400, Problem{string(r)})
	case errors.Is(err, errBusy):
		answer(w, 503, Problem{err.Error()})
	default:
		log.Print(err)
		answer(w, 500, Problem{"internal"})
	}
}

func getOrder(readers Pool) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		id, err := strconv.Atoi(r.PathValue("id"))
		if err != nil {
			fail(w, refusal("the id is not a number"))
			return
		}
		order, err := borrow(readers, func(db *sql.Conn) (*Order, error) { return orderByID(db, id) })
		switch {
		case err != nil:
			fail(w, err)
		case order == nil:
			answer(w, 404, Problem{"no such order"})
		default:
			answer(w, 200, order)
		}
	}
}

// getSummary makes four queries at the same time, each with a connection of
// its own.
func getSummary(readers Pool) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		id, err := strconv.Atoi(r.PathValue("id"))
		if err != nil {
			fail(w, refusal("the id is not a number"))
			return
		}
		var s Summary
		var errs [4]error
		var wg sync.WaitGroup
		wg.Go(func() {
			s.Customer, errs[0] = borrow(readers, func(db *sql.Conn) (*Customer, error) { return customerByID(db, id) })
		})
		wg.Go(func() {
			s.Recent, errs[1] = borrow(readers, func(db *sql.Conn) ([]RecentOrder, error) { return recentOrders(db, id) })
		})
		wg.Go(func() {
			s.Totals, errs[2] = borrow(readers, func(db *sql.Conn) (Totals, error) { return totals(db, id) })
		})
		wg.Go(func() {
			s.Favourites, errs[3] = borrow(readers, func(db *sql.Conn) ([]Favourite, error) { return favourites(db, id) })
		})
		wg.Wait()
		if err := errors.Join(errs[:]...); err != nil {
			fail(w, err)
			return
		}
		if s.Customer == nil {
			answer(w, 404, Problem{"no such customer"})
			return
		}
		answer(w, 200, &s)
	}
}

// readWanted reads and checks the body.
func readWanted(r *http.Request) (*Wanted, error) {
	var w Wanted
	if err := json.NewDecoder(r.Body).Decode(&w); err != nil {
		return nil, refusal(err.Error())
	}
	if w.Customer == nil {
		return nil, refusal("customer is missing")
	}
	if len(w.Lines) == 0 || len(w.Lines) > 20 {
		return nil, refusal("an order has 1 to 20 lines")
	}
	for _, l := range w.Lines {
		if l.Product == nil || l.Quantity == nil {
			return nil, refusal("a line has a product and a quantity")
		}
		if *l.Quantity < 1 || *l.Quantity > 100 {
			return nil, refusal("a quantity is from 1 to 100")
		}
	}
	return &w, nil
}

func post[T any](pool Pool, status int, work func(*sql.Conn, *Wanted) (*T, error)) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		wanted, err := readWanted(r)
		if err != nil {
			fail(w, err)
			return
		}
		value, err := borrow(pool, func(db *sql.Conn) (*T, error) { return work(db, wanted) })
		if err != nil {
			fail(w, err)
			return
		}
		answer(w, status, value)
	}
}

func main() {
	size, err := strconv.Atoi(os.Args[3])
	check(err)
	writers := newPool(os.Args[1], 1)
	readers := newPool(os.Args[1], size)
	mux := http.NewServeMux()
	mux.HandleFunc("GET /orders/{id}", getOrder(readers))
	mux.HandleFunc("GET /customers/{id}/summary", getSummary(readers))
	mux.HandleFunc("POST /quote", post(readers, 200, quoteFor))
	mux.HandleFunc("POST /orders", post(writers, 201, placeOrder))
	log.Fatal(http.ListenAndServe("127.0.0.1:"+os.Args[2], mux))
}
