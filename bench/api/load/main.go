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
// The load generator of bench/api: a fixed rate of mixed requests.
//
//	load ADDRESS RATE SECONDS CONNECTIONS SEED
//
// Requests are due at the times of a Poisson process and are dealt to the
// connections in turn. A connection with a request still in flight when its
// next is due sends it late, and the request is timed from when it was due,
// so a stall in the server shows in every request that waited through it. A
// connection that was idle and woke late is timed from when it woke: that
// delay is this program's, and is reported by itself as wake_p99_us.
//
// A server that cannot keep up is given one second after the last request was
// due; what has not been sent by then is counted as unsent.
//
// Prints one JSON object. Latencies are in microseconds, for all requests and
// for each kind.
package main

import (
	"bufio"
	"encoding/json"
	"fmt"
	"io"
	"math/rand/v2"
	"net"
	"os"
	"runtime/debug"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	orders   = 100_000
	products = 1_000
	// Orders are placed by the customers above this one, and only the others
	// are read, so what the reads return does not depend on the writes.
	readCustomers = 9_000
	customers     = 10_000
)

var kinds = []string{"order", "quote", "summary", "place"}

type sample struct {
	kind int
	ns   int64
	wake int64 // -1 if the connection was busy when the request was due
}

type result struct {
	samples  []sample
	statuses map[int]int
	failed   int
	unsent   int
}

// request appends the next request to buf and returns its kind.
func request(buf []byte, r *rand.Rand, body []byte) ([]byte, int, []byte) {
	get := func(path string, id int) []byte {
		buf = append(buf, "GET "...)
		buf = append(buf, path...)
		return strconv.AppendInt(buf, int64(id), 10)
	}
	switch p := r.IntN(100); {
	case p < 50:
		id := 1 + r.IntN(orders)
		if r.IntN(100) == 0 {
			id += 1_000_000_000
		}
		buf = get("/orders/", id)
		return append(buf, " HTTP/1.1\r\nHost: localhost\r\n\r\n"...), 0, body
	case p < 75:
		body = wanted(body[:0], r, 1+r.IntN(readCustomers))
		return post(buf, "/quote", body), 1, body
	case p < 95:
		buf = get("/customers/", 1+r.IntN(readCustomers))
		return append(buf, "/summary HTTP/1.1\r\nHost: localhost\r\n\r\n"...), 2, body
	default:
		body = wanted(body[:0], r, readCustomers+1+r.IntN(customers-readCustomers))
		return post(buf, "/orders", body), 3, body
	}
}

func post(buf []byte, path string, body []byte) []byte {
	buf = fmt.Appendf(buf, "POST %s HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: %d\r\n\r\n", path, len(body))
	return append(buf, body...)
}

func wanted(body []byte, r *rand.Rand, customer int) []byte {
	body = fmt.Appendf(body, `{"customer":%d,"lines":[`, customer)
	for i := range 1 + r.IntN(5) {
		if i > 0 {
			body = append(body, ',')
		}
		body = fmt.Appendf(body, `{"product":%d,"quantity":%d}`, 1+r.IntN(products), 1+r.IntN(10))
	}
	return append(body, "]}"...)
}

// response reads one response and returns its status.
func response(in *bufio.Reader) (int, error) {
	line, err := in.ReadSlice('\n')
	if err != nil {
		return 0, err
	}
	if len(line) < 12 {
		return 0, fmt.Errorf("bad status line %q", line)
	}
	status, err := strconv.Atoi(string(line[9:12]))
	if err != nil {
		return 0, err
	}
	length, chunked := 0, false
	for {
		line, err := in.ReadSlice('\n')
		if err != nil {
			return 0, err
		}
		if len(line) <= 2 {
			break
		}
		if v, ok := header(line, "content-length:"); ok {
			if length, err = strconv.Atoi(v); err != nil {
				return 0, err
			}
		} else if v, ok := header(line, "transfer-encoding:"); ok {
			chunked = v == "chunked"
		}
	}
	if !chunked {
		_, err = in.Discard(length)
		return status, err
	}
	for {
		line, err := in.ReadSlice('\n')
		if err != nil {
			return 0, err
		}
		n, err := strconv.ParseInt(strings.TrimSpace(string(line)), 16, 64)
		if err != nil {
			return 0, err
		}
		if _, err := in.Discard(int(n) + 2); err != nil {
			return 0, err
		}
		if n == 0 {
			return status, nil
		}
	}
}

func header(line []byte, name string) (string, bool) {
	if len(line) < len(name) || !strings.EqualFold(string(line[:len(name)]), name) {
		return "", false
	}
	return strings.TrimSpace(string(line[len(name):])), true
}

func client(addr string, due []time.Duration, start time.Time, giveUp time.Duration, seed uint64) (res result) {
	res.statuses = map[int]int{}
	res.samples = make([]sample, 0, len(due))
	conn, err := net.Dial("tcp", addr)
	if err != nil {
		res.failed = len(due)
		return
	}
	defer conn.Close()
	in := bufio.NewReaderSize(conn, 16384)
	r := rand.New(rand.NewPCG(seed, 7))
	buf, body := make([]byte, 0, 1024), make([]byte, 0, 1024)
	for i, d := range due {
		if time.Since(start) > giveUp {
			res.unsent = len(due) - i
			return
		}
		var kind int
		buf, kind, body = request(buf[:0], r, body)
		from, wake := d, int64(-1)
		if wait := d - time.Since(start); wait > 0 {
			time.Sleep(wait)
			from = time.Since(start)
			wake = int64(from - d)
		}
		if _, err = conn.Write(buf); err == nil {
			var status int
			if status, err = response(in); err == nil {
				res.statuses[status]++
				res.samples = append(res.samples, sample{kind, int64(time.Since(start) - from), wake})
				continue
			}
		}
		fmt.Fprintln(os.Stderr, "load:", err)
		res.failed += len(due) - i
		return
	}
	return
}

func percentiles(ns []int64) map[string]float64 {
	slices.Sort(ns)
	at := func(p float64) float64 {
		if len(ns) == 0 {
			return 0
		}
		return float64(ns[min(len(ns)-1, int(p*float64(len(ns))))]) / 1000
	}
	return map[string]float64{"p50": at(.5), "p99": at(.99), "p999": at(.999), "max": at(1)}
}

func main() {
	if len(os.Args) != 6 {
		fmt.Fprintln(os.Stderr, "load ADDRESS RATE SECONDS CONNECTIONS SEED")
		os.Exit(2)
	}
	arg := func(i int) float64 {
		v, err := strconv.ParseFloat(os.Args[i], 64)
		if err != nil {
			panic(err)
		}
		return v
	}
	// Little is allocated during a run; no collection should be part of it.
	debug.SetGCPercent(-1)
	debug.SetMemoryLimit(2 << 30)
	rate, conns, seed := arg(2), int(arg(4)), uint64(arg(5))
	length := time.Duration(arg(3) * float64(time.Second))

	r := rand.New(rand.NewPCG(seed, 1))
	due := make([][]time.Duration, conns)
	total := 0
	for t := 0.0; ; total++ {
		t += r.ExpFloat64() / rate
		d := time.Duration(t * float64(time.Second))
		if d >= length {
			break
		}
		due[total%conns] = append(due[total%conns], d)
	}

	results := make([]result, conns)
	start := time.Now().Add(50 * time.Millisecond)
	var wg sync.WaitGroup
	for c := range conns {
		wg.Go(func() { results[c] = client(os.Args[1], due[c], start, length+time.Second, seed<<20+uint64(c)) })
	}
	wg.Wait()
	took := time.Since(start).Seconds()

	statuses, failed, unsent, late := map[int]int{}, 0, 0, 0
	var all, wakes []int64
	byKind := make([][]int64, len(kinds))
	for _, res := range results {
		failed += res.failed
		unsent += res.unsent
		for s, n := range res.statuses {
			statuses[s] += n
		}
		for _, s := range res.samples {
			all = append(all, s.ns)
			byKind[s.kind] = append(byKind[s.kind], s.ns)
			if s.wake < 0 {
				late++
			} else {
				wakes = append(wakes, s.wake)
			}
		}
	}
	out := map[string]any{
		"requests": total, "failed": failed, "unsent": unsent, "seconds": took, "got_per_s": float64(len(all)) / took,
		"statuses": statuses, "all": percentiles(all), "queued": late,
		"wake_p99_us": percentiles(wakes)["p99"],
	}
	for i, k := range kinds {
		out[k] = percentiles(byKind[i])
	}
	enc := json.NewEncoder(io.Writer(os.Stdout))
	if err := enc.Encode(out); err != nil {
		panic(err)
	}
}
