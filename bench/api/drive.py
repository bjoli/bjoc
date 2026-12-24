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

"""One JSON API in Bjolang, C# and Go, at fixed request rates.

README.md has the specification, and what is and is not the same in the three.

    bench/api/drive.py --build                       # build the servers and the load
    bench/api/drive.py --check                       # compare the servers' replies
    bench/api/drive.py                               # the default rates, 3 trials: 8 minutes
    bench/api/drive.py --rates 5000,20000 --trials 1 --only bjolang,csharp

Each run has a server of its own on a fresh copy of the database in /dev/shm,
so the disk is not measured. The server is pinned to CPUs 0-11 and the load to
12-23 (on this 5900X 2k and 2k+1 share a core: six whole cores each). It is
warmed up, and then loaded for --seconds.

Both .NET servers run with server GC, and with DATAS off, which is what a
Bjolang program with server GC gets. Go runs twice: as it is, and as `Go, N
MiB`, with GOGC off and GOMEMLIMIT at the largest .NET peak so far.

`cores` is CPU time over wall time in the measured seconds, and `peak MB` the
most resident memory the server held at any time.
"""
import argparse, json, os, random, shutil, signal, socket, statistics, subprocess, sys, time
import http.client
import data

HERE = os.path.dirname(os.path.abspath(__file__))
PORT = 8091
TICK = os.sysconf("SC_CLK_TCK")
DOTNET = dict(DOTNET_gcServer="1", DOTNET_gcConcurrent="1", DOTNET_GCDynamicAdaptationMode="0")
SERVERS = {
    "bjolang": ("Bjolang", ["dotnet", f"{HERE}/bjolang/.bjo/build/src/main.exe"], DOTNET),
    "bjolang-fiber": ("Bjolang, pool fiber", [], DOTNET),
    "csharp": ("C#", ["dotnet", f"{HERE}/csharp/bin/Release/net11.0/OrdersApi.dll"], DOTNET),
    "go": ("Go", [f"{HERE}/go/orders-api"], {}),
    "go-matched": ("Go, %d MiB", [f"{HERE}/go/orders-api"], {}),
}


def build():
    bjo = os.path.join(HERE, "..", "..", "bjo", "bjo")
    jobs = [([bjo, "build"], "bjolang"),
            (["dotnet", "build", "-c", "Release", "-v", "q", "-nologo"], "csharp"),
            (["go", "build", "-o", "orders-api", "."], "go"),
            (["go", "build", "-o", "load", "."], "load")]
    for command, where in jobs:
        print("building", where, flush=True)
        subprocess.run(command, cwd=os.path.join(HERE, where), check=True, stdin=subprocess.DEVNULL)


class Server:
    def __init__(self, key, pristine, readers, memory=0):
        with socket.socket() as s:
            if s.connect_ex(("127.0.0.1", PORT)) == 0:
                raise SystemExit(f"something already listens on {PORT}")
        self.dir = f"{pristine}.{key}"
        os.makedirs(self.dir)
        shutil.copy(pristine, f"{self.dir}/api.db")
        _, command, env = SERVERS[key]
        extra = []
        if key == "bjolang-fiber":
            command, extra = SERVERS["bjolang"][1], ["fiber"]
        if memory:
            env = dict(env, GOGC="off", GOMEMLIMIT=f"{memory}MiB")
        # taskset execs the server, so this pid is the server's own.
        self.p = subprocess.Popen(
            ["taskset", "-c", "0-11", *command, f"{self.dir}/api.db", str(PORT), str(readers), *extra],
            env=dict(os.environ, **env), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)

    def __enter__(self):
        for _ in range(100):
            try:
                if call("GET", "/orders/1")[0] == 200:
                    return self
            except OSError:
                time.sleep(0.1)
        self.__exit__()
        raise SystemExit("the server did not come up")

    def __exit__(self, *_):
        self.p.send_signal(signal.SIGINT)
        try:
            self.p.wait(5)
        except subprocess.TimeoutExpired:
            self.p.kill()
            self.p.wait()
        shutil.rmtree(self.dir)

    def cpu_s(self):
        f = open(f"/proc/{self.p.pid}/stat").read().rsplit(")", 1)[1].split()
        return (int(f[11]) + int(f[12])) / TICK

    def peak_mb(self):
        for line in open(f"/proc/{self.p.pid}/status"):
            if line.startswith("VmHWM"):
                return int(line.split()[1]) / 1024


def call(method, path, body=None):
    c = http.client.HTTPConnection("127.0.0.1", PORT, timeout=5)
    c.request(method, path, body, {"Content-Type": "application/json"} if body else {})
    r = c.getresponse()
    text = r.read()
    c.close()
    return r.status, text


def requests():
    """What --check sends, in order: (method, path, body)."""
    r = random.Random(2)

    def body(customer):
        return json.dumps({"customer": customer, "lines": [
            {"product": r.randint(1, 1000), "quantity": r.randint(1, 10)} for _ in range(r.randint(1, 5))]})
    out = [("GET", f"/orders/{r.randint(1, data.ORDERS)}", None) for _ in range(100)]
    out += [("GET", f"/customers/{r.randint(1, 9000)}/summary", None) for _ in range(100)]
    out += [("POST", "/quote", body(r.randint(1, 9000))) for _ in range(100)]
    out += [("POST", "/orders", body(r.randint(9001, 10000))) for _ in range(20)]
    out += [("GET", f"/orders/{data.ORDERS + i}", None) for i in range(1, 22)]
    out += [("GET", "/customers/99999/summary", None), ("GET", "/orders/x", None), ("GET", "/none", None)]
    line = {"product": 1, "quantity": 1}
    for bad in ('{"customer":1', "[]", '{"lines":[]}', '{"customer":1,"lines":[]}',
                json.dumps({"customer": 1, "lines": [line] * 21}),
                json.dumps({"customer": 1, "lines": [dict(line, quantity=0)]}),
                json.dumps({"customer": 1, "lines": [dict(line, quantity=101)]}),
                json.dumps({"customer": 1, "lines": [dict(line, quantity="1")]}),
                json.dumps({"customer": 1, "lines": [{"product": 1}]}),
                json.dumps({"customer": 1, "lines": [line, dict(line, product=5000)]}),
                json.dumps({"customer": 77777, "lines": [line]})):
        out += [("POST", "/quote", bad), ("POST", "/orders", bad)]
    # A refused order leaves nothing behind: the next one has the next id.
    return out + [("POST", "/orders", body(9500))]


def check(pristine, readers):
    replies = {}
    for key in ("bjolang", "bjolang-fiber", "csharp", "go"):
        with Server(key, pristine, readers):
            replies[key] = [call(*q) for q in requests()]
    seen, wrong = {}, 0
    for i, q in enumerate(requests()):
        got = []
        for key in replies:
            status, text = replies[key][i]
            # The texts of errors differ, and an unknown path has no JSON.
            got.append((status, json.loads(text) if status < 300 else None))
        seen[got[0][0]] = seen.get(got[0][0], 0) + 1
        if any(g != got[0] for g in got):
            wrong += 1
            print("differs:", *q)
            for key in replies:
                print(f"  {key:14}", *replies[key][i])
    print(f"{len(requests())} requests, {wrong} answered differently; statuses {seen}")
    return wrong


def load(rate, seconds, connections, seed):
    out = subprocess.run(["taskset", "-c", "12-23", f"{HERE}/load/load", f"127.0.0.1:{PORT}",
                          str(rate), str(seconds), str(connections), str(seed)],
                         stdin=subprocess.DEVNULL, capture_output=True, text=True, check=True)
    if out.stderr:
        print(out.stderr[:500], file=sys.stderr)
    return json.loads(out.stdout)


def measure(key, pristine, a, rate, seed, memory):
    with Server(key, pristine, a.readers, memory) as s:
        load(min(rate, a.warm_rate), a.warm_up, a.connections, seed + 1000)
        c0, t0 = s.cpu_s(), time.time()
        r = load(rate, a.seconds, a.connections, seed)
        r["cores"] = (s.cpu_s() - c0) / (time.time() - t0)
        r["peak_mb"] = s.peak_mb()
    bad = sum(n for status, n in r["statuses"].items() if status not in ("200", "201", "404"))
    r["errors"] = bad + r["failed"] + r["unsent"]
    return r


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--build", action="store_true")
    ap.add_argument("--check", action="store_true")
    ap.add_argument("--rates", default="5000,15000,25000")
    ap.add_argument("--trials", type=int, default=3)
    ap.add_argument("--seconds", type=float, default=5)
    ap.add_argument("--warm-up", type=float, default=5)
    ap.add_argument("--warm-rate", type=int, default=20000)
    ap.add_argument("--connections", type=int, default=256)
    ap.add_argument("--readers", type=int, default=8)
    ap.add_argument("--only", default="bjolang,csharp,go,go-matched")
    ap.add_argument("--json", help="also write every run to this file")
    a = ap.parse_args()
    if a.build:
        return build()
    pristine = f"/dev/shm/bench-api-{os.getpid()}"
    data.make(pristine)
    try:
        if a.check:
            return 1 if check(pristine, a.readers) else 0
        run(a, pristine)
    finally:
        for f in (pristine, pristine + "-wal", pristine + "-shm"):
            if os.path.exists(f):
                os.remove(f)


def run(a, pristine):
    keys, rates = a.only.split(","), [int(r) for r in a.rates.split(",")]
    runs, net_peak = {}, 0
    for trial in range(a.trials):
        for rate in rates:
            for key in keys:
                memory = int(net_peak or 400) if key == "go-matched" else 0
                r = measure(key, pristine, a, rate, trial + 1, memory)
                if not key.startswith("go"):
                    net_peak = max(net_peak, r["peak_mb"])
                runs.setdefault((rate, key), []).append(r)
                print(f"  {rate} {key}: {r['got_per_s']:.0f}/s, p50 {r['all']['p50'] / 1000:.2f}, "
                      f"p99 {r['all']['p99'] / 1000:.2f}, p99.9 {r['all']['p999'] / 1000:.2f} ms, "
                      f"{r['cores']:.2f} cores, {r['unsent']} unsent", file=sys.stderr, flush=True)
    if a.json:
        json.dump([dict(r, rate=rate, server=key) for (rate, key), rs in runs.items() for r in rs],
                  open(a.json, "w"))
    print(f"{a.seconds:g} s a run after a warm-up of {a.warm_up:g} s, medians of {a.trials}; "
          f"{a.connections} connections, {a.readers} reading database connections")
    cols = ["got/s", "errors", "p50 ms", "p99 ms", "p99.9 ms", "max ms", "cores", "peak MB", "wake p99"]
    for rate in rates:
        print(f"\n{rate} requests/s".ljust(25) + "".join(c.rjust(10) for c in cols))
        for key in keys:
            rs = runs[rate, key]
            m = lambda f: statistics.median(f(r) for r in rs)
            name = SERVERS[key][0]
            row = [f"{m(lambda r: r['got_per_s']):.0f}", f"{sum(r['errors'] for r in rs)}",
                   *(f"{m(lambda r: r['all'][p]) / 1000:.2f}" for p in ("p50", "p99", "p999", "max")),
                   f"{m(lambda r: r['cores']):.2f}", f"{m(lambda r: r['peak_mb']):.0f}",
                   f"{m(lambda r: r['wake_p99_us']) / 1000:.2f}"]
            print((name % net_peak if "%" in name else name).ljust(24) + "".join(v.rjust(10) for v in row))
        print("  p50 / p99 ms by kind")
        for key in keys:
            rs = runs[rate, key]
            print("  " + key.ljust(22) + "".join(
                f"{k:>10} {statistics.median(r[k]['p50'] for r in rs) / 1000:.2f} /"
                f" {statistics.median(r[k]['p99'] for r in rs) / 1000:.2f}"
                for k in ("order", "quote", "summary", "place")))


if __name__ == "__main__":
    sys.exit(main())
