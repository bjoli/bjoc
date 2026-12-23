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

// A deadline and a withdrawn request, against bench/nack/bjolang/nack.bjo.
//
//	nack MODE [REPS [CLIENTS [REQUESTS]]]
//
// CLIENTS goroutines each do REQUESTS operations, one after the other, on 16
// servers. The modes:
//
//   - within: a request to a shard and its reply, or None after a second.
//   - nack-abort, nack-ctx: borrows a connection from a pool within a second,
//     works, and returns it.
//   - race-abort, race-ctx: the same, from whichever of two pools hands one
//     over first. The other pool's offer is withdrawn.
//
// A pool holds 8 connections. It hands one over with an unbuffered send that
// it races against the borrower's withdrawal, so it knows whether the borrower
// has the connection or it still has it. In the -abort modes the withdrawal is
// a channel that the borrower closes; in the -ctx modes it is the Done channel
// of the context.WithTimeout that is also the deadline.
//
// Requests to a pool go through a channel with room for all of them, so that
// a borrower asking two pools does not wait for the one while the other waits
// for it.
//
// lost is the number of connections missing from the pools at the end of a
// rep, and must be 0. nacks is the number of offers that were withdrawn.
package main

import (
	"context"
	"fmt"
	"os"
	"runtime"
	"slices"
	"strconv"
	"sync"
	"syscall"
	"time"
)

const (
	servers    = 16
	perPool    = 8
	keys       = 16384
	decodeWork = 100
	serveWork  = 20
	deadline   = time.Second
)

func crunch(n, seed int) int {
	x := seed
	for i := 0; i < n; i++ {
		x = (x*31 + i) % 1000003
	}
	return x
}

// The shards of mode within.

type Req struct {
	key   int
	reply chan int
}

func shard(reqs <-chan Req, quit <-chan int, done *sync.WaitGroup) {
	defer done.Done()
	for {
		select {
		case r := <-reqs:
			r.reply <- crunch(serveWork, r.key)
		case <-quit:
			return
		}
	}
}

func request(reqs chan<- Req, key int) bool {
	reply := make(chan int)
	reqs <- Req{key, reply}
	t := time.NewTimer(deadline)
	select {
	case <-reply:
		t.Stop()
		return true
	case <-t.C:
		return false
	}
}

// The pools.

type Get struct {
	reply     chan int
	withdrawn <-chan struct{}
}

type Pool struct {
	gets chan Get
	puts chan int
	quit chan int
}

// Whether the borrower took the connection.
func offer(g Get, conn int) bool {
	select {
	case g.reply <- conn:
		return true
	case <-g.withdrawn:
		return false
	}
}

func (p *Pool) serve(id int, free, nacks *int, done *sync.WaitGroup) {
	defer done.Done()
	conns := make([]int, 0, perPool)
	for i := 0; i < perPool; i++ {
		conns = append(conns, id*perPool+i)
	}
	var waiting []Get
	refused := 0
	for {
		select {
		case g := <-p.gets:
			if n := len(conns); n == 0 {
				waiting = append(waiting, g)
			} else if offer(g, conns[n-1]) {
				conns = conns[:n-1]
			} else {
				refused++
			}
		case c := <-p.puts:
			taken := false
			for !taken && len(waiting) > 0 {
				g := waiting[0]
				waiting[0] = Get{}
				waiting = waiting[1:]
				if taken = offer(g, c); !taken {
					refused++
				}
			}
			if !taken {
				conns = append(conns, c)
			}
		case <-p.quit:
			*free, *nacks = len(conns), refused
			return
		}
	}
}

func borrowAbort(p *Pool) (int, bool) {
	reply := make(chan int)
	abort := make(chan struct{})
	p.gets <- Get{reply, abort}
	t := time.NewTimer(deadline)
	select {
	case c := <-reply:
		t.Stop()
		return c, true
	case <-t.C:
		close(abort)
		return 0, false
	}
}

func borrowCtx(ctx context.Context, p *Pool) (int, bool) {
	reply := make(chan int)
	p.gets <- Get{reply, ctx.Done()}
	select {
	case c := <-reply:
		return c, true
	case <-ctx.Done():
		return 0, false
	}
}

// Closing abort withdraws the request that lost, and both at the deadline.
func raceAbort(a, b *Pool) (int, bool) {
	fromA, fromB := make(chan int), make(chan int)
	abort := make(chan struct{})
	defer close(abort)
	a.gets <- Get{fromA, abort}
	b.gets <- Get{fromB, abort}
	t := time.NewTimer(deadline)
	select {
	case c := <-fromA:
		t.Stop()
		return c, true
	case c := <-fromB:
		t.Stop()
		return c, true
	case <-t.C:
		return 0, false
	}
}

func raceCtx(parent context.Context, a, b *Pool) (int, bool) {
	ctx, cancel := context.WithTimeout(parent, deadline)
	defer cancel()
	fromA, fromB := make(chan int), make(chan int)
	a.gets <- Get{fromA, ctx.Done()}
	b.gets <- Get{fromB, ctx.Done()}
	select {
	case c := <-fromA:
		return c, true
	case c := <-fromB:
		return c, true
	case <-ctx.Done():
		return 0, false
	}
}

type clientOut struct {
	samples  []int64
	timeouts int
	work     int64
}

func client(mode string, c, requests int, reqs []chan Req, pools []*Pool) clientOut {
	s := int64(c + 1)
	out := clientOut{samples: make([]int64, 0, requests/8+1)}
	for i := 0; i < requests; i++ {
		var t0 time.Time
		if i%8 == 0 {
			t0 = time.Now()
		}
		s = (s*1103515245 + 12345) % 2147483648
		key := int(s % keys)
		out.work += int64(crunch(decodeWork, key))
		at := key % servers
		ok := false
		if mode == "within" {
			ok = request(reqs[at], key)
		} else {
			// Another pool than `at`.
			other := (at + 1 + key/servers%(servers-1)) % servers
			var conn int
			switch mode {
			case "nack-abort":
				conn, ok = borrowAbort(pools[at])
			case "nack-ctx":
				ctx, cancel := context.WithTimeout(context.Background(), deadline)
				conn, ok = borrowCtx(ctx, pools[at])
				cancel()
			case "race-abort":
				conn, ok = raceAbort(pools[at], pools[other])
			case "race-ctx":
				conn, ok = raceCtx(context.Background(), pools[at], pools[other])
			}
			if ok {
				out.work += int64(crunch(serveWork, key))
				pools[conn/perPool].puts <- conn
			}
		}
		if !ok {
			out.timeouts++
		}
		if i%8 == 0 {
			out.samples = append(out.samples, int64(time.Since(t0)))
		}
	}
	return out
}

func cpuMs() int64 {
	var ru syscall.Rusage
	syscall.Getrusage(syscall.RUSAGE_SELF, &ru)
	return (ru.Utime.Nano() + ru.Stime.Nano()) / 1_000_000
}

func rep(mode string, n, clients, requests int) {
	reqs := make([]chan Req, servers)
	quits := make([]chan int, servers)
	pools := make([]*Pool, servers)
	free, nacks := make([]int, servers), make([]int, servers)
	var done sync.WaitGroup
	done.Add(servers)
	for i := range servers {
		quits[i] = make(chan int)
		if mode == "within" {
			reqs[i] = make(chan Req)
			go shard(reqs[i], quits[i], &done)
		} else {
			pools[i] = &Pool{make(chan Get, 64*clients), make(chan int), quits[i]}
			go pools[i].serve(i, &free[i], &nacks[i], &done)
		}
	}
	runtime.GC()

	var mem runtime.MemStats
	runtime.ReadMemStats(&mem)
	a0, gc0 := mem.TotalAlloc, mem.NumGC
	t0 := time.Now()
	c0 := cpuMs()
	outs := make([]clientOut, clients)
	var wg sync.WaitGroup
	wg.Add(clients)
	for c := 0; c < clients; c++ {
		go func() {
			outs[c] = client(mode, c, requests, reqs, pools)
			wg.Done()
		}()
	}
	wg.Wait()
	wall := time.Since(t0).Milliseconds()
	cpu := cpuMs() - c0
	runtime.ReadMemStats(&mem)
	alloc, gcs := mem.TotalAlloc-a0, mem.NumGC-gc0

	for i := range servers {
		quits[i] <- 0
	}
	done.Wait()
	lost, refused := 0, 0
	if mode != "within" {
		lost = servers * perPool
		for i := range servers {
			lost -= free[i]
			refused += nacks[i]
		}
	}
	var samples []int64
	var work int64
	timeouts := 0
	for _, o := range outs {
		samples = append(samples, o.samples...)
		timeouts += o.timeouts
		work += o.work
	}
	slices.Sort(samples)
	at := func(per, of int) int64 { return samples[len(samples)*per/of] }
	if n > 0 {
		fmt.Printf("rep %d wall_ms %d cpu_ms %d p50_ns %d p99_ns %d p999_ns %d timeouts %d lost %d dropped 0 nacks %d work %d alloc_b %d gcs %d\n",
			n, wall, cpu, at(50, 100), at(99, 100), at(999, 1000), timeouts, lost, refused, work, alloc, gcs)
	}
}

func main() {
	arg := func(i, or int) int {
		if len(os.Args) > i {
			v, err := strconv.Atoi(os.Args[i])
			if err != nil {
				panic(err)
			}
			return v
		}
		return or
	}
	mode, reps, clients, requests := os.Args[1], arg(2, 5), arg(3, 1000), arg(4, 1000)
	for n := 0; n <= reps; n++ {
		rep(mode, n, clients, requests)
	}
}
