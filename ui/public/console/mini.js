/* With ?job=ID this page is the own window of that one job.
   Side monitor: a tape for each job under way. When one ends its tape jumps out with a stamp and the window hops; the result stays until you look. */
const $m = FC.$, h4 = FC.h, cards = new Map(), seen4 = new Set(), LIVE4 = ["Running", "Paused", "Stopping"], ENDED = ["Completed", "CompletedWithErrors", "Failed", "Interrupted"]; FC.inView = () => true; // no pop-up messages in here
const P = { pause: "M4 3h3v10H4zM9 3h3v10H9z", go: "M4 2.5l9 5.5-9 5.5z", x: "M4.200 3l3.800 3.800L11.800 3 13 4.200 9.200 8l3.800 3.800L11.800 13 8 9.200 4.200 13 3 11.800 6.800 8 3 4.200z", stop: "M3.5 3.5h9v9h-9z" };
const ico = (d) => { const e = document.createElement("span"); e.innerHTML = `<svg viewBox="0 0 16 16"><path d="${d}"/></svg>`; return e.firstChild; };
const put = (e, t) => { if (e.textContent !== t) e.textContent = t; }, clock = (t) => new Date(t).toLocaleTimeString("en-IE", { hour: "2-digit", minute: "2-digit" });
const stampOf = (j) => (j.state === "Completed" ? (j.o.dryRun ? "REHEARSED" : j.o.checkOnly ? "CHECKED" : "DONE") : j.state === "CompletedWithErrors" ? (j.failed ? `${FC.num(j.failed)} PROBLEM${j.failed === 1 ? "" : "S"}` : "LOOK HERE") : j.state === "Interrupted" ? "CUT OFF" : "FAILED");
const plain = (j) => j.o.dryRun || j.o.checkOnly, over4 = (j) => !LIVE4.includes(j.state) && j.state !== "Queued";
// how it ended, in a few words: always says whether there were problems
const verdict = (j) => (j.state === "Completed" ? (plain(j) ? FC.status(j) : "No problems") : j.failed ? `${FC.num(j.failed)} problem${j.failed === 1 ? "" : "s"}` : FC.status(j));
const line = (j) => (j.state === "Running" ? `${j.rate.toFixed(0)} MB/s, ${FC.status(j)}` : j.state === "Completed" ? "Done. " + verdict(j) : j.failed && over4(j) ? `${FC.STATE[j.state].split(",")[0]}. ${verdict(j)}` : FC.STATE[j.state]);
let pick = null; const choose = (id) => { pick = id; $m("#list").scrollTop = 0; paint4(); };
// the same rule as Clear finished in DubDeck: what is really done goes to History, anything else only leaves this window
const filed = (j) => j.state === "Completed" && !j.schedule;
const clear4 = async (js) => { for (const j of js) { seen4.delete(j.id); if (pick === j.id) pick = null; if (filed(j)) await FC.act.remove(j); } paint4(); if (!cards.size) FC.host("miniDone").catch(() => {}); };
const clearTip = (j) => (filed(j) ? "Clear: moves this job to History" : "Clear: takes it out of this window. It stays in the job list.");
const card = (j) => {
  const t = FC.tape(), pc = h4("strong"), sp = h4("b"), k = h4("div", { class: "k" }), bar = h4("i"), stamp = h4("div", { class: "stamp" }), nm = h4("div", { class: "nm" }), st = h4("div", { class: "st" }), errs = h4("ul", { class: "er" }), file = h4("span"), why = h4("div", { class: "why" }), g = {};
  const level = (l) => { const i = h4("i"), n = h4("b"); return { i, n, el: h4("div", { class: "lvl" }, h4("small", {}, l), h4("div", {}, i), n) }; }, now = level("Now"), avg = level("Average");
  const cell = (id) => { const l = h4("small"), v = h4("b"); g[id] = (a, b) => { put(l, a); put(v, b); }; return h4("div", {}, l, v); };
  const act = h4("div", { class: "after" });
  const el = h4("div", { onclick: (e) => { if (el.classList.contains("s") && !e.target.closest(".k")) choose(j.id); } }, h4("div", { class: "bay" }, t.el, stamp), h4("div", { class: "tx" }, nm, h4("div", { class: "r" }, pc, sp, k), h4("div", { class: "pb" }, bar), st), h4("div", { class: "vu" }, now.el, avg.el), h4("div", { class: "file" }, file), why, errs, h4("div", { class: "gr" }, cell("a"), cell("b"), cell("c"), cell("d")), act); let was = "", rang = "";
  const key = (l, d, a) => h4("button", { "aria-label": `${l} ${j.name}`, title: l, onclick: () => a(j) }, ico(d));
  return { el, rang: () => { rang = "rang"; }, paint: (x, full) => {
    j = x; t.paint(j); const run = j.state === "Running", over = over4(j);
    el.className = ["m", FC.tone(j), full ? "" : "s", over ? "over" : "", ENDED.includes(j.state) ? "end" : "", rang].join(" "); el.title = `${j.name}\n${j.src} to ${j.dst}${full ? "" : "\nPress to show this job on top"}`; put(nm, FC.mid(j.name, full ? 32 : 26)); put(st, full ? `To ${FC.mid(j.dst, 34)}` : line(j)); put(pc, Math.floor(FC.pct(j)) + "%"); bar.style.width = FC.pct(j) + "%";
    const zero = j.o.dryRun || j.o.checkOnly; put(sp, over ? (j.avg >= .5 && !zero ? `${j.avg.toFixed(0)} MB/s average` : "") : run ? `${j.rate.toFixed(0)} MB/s` : FC.STATE[j.state]); put(stamp, ENDED.includes(j.state) ? stampOf(j) : "");
    const kk = j.state + full + !!j.done + !!j.schedule; if (was !== kk) { was = kk; // the same choices as the job's row in DubDeck
      const can = FC.buttons(j).filter(([a]) => a !== "start" || !/^Completed/.test(j.state)), pic = { pause: P.pause, stop: P.stop };
      k.replaceChildren(...(over && full ? [] : can.map(([a, l]) => key(l, pic[a] || P.go, FC.act[a]))), ...(over && !full ? [Object.assign(key("Clear", P.x, () => clear4([j])), { title: clearTip(j) })] : []));
      act.replaceChildren(...(over ? [...can.map(([a, l]) => h4("button", { class: "first", onclick: () => FC.act[a](j) }, l)), FC.inApp && h4("button", { onclick: () => FC.act.folder(j) }, "Open folder"), h4("button", { onclick: () => openMain(j.id) }, j.failed ? "See problems" : "Details"), !only && h4("button", { title: clearTip(j), onclick: () => clear4([j]) }, "Clear")].filter(Boolean) : [])); }
    if (!full) return;
    const top = FC.scale(j); put(now.n, run ? j.rate.toFixed(0) : "0"); put(avg.n, j.avg.toFixed(0)); now.i.style.width = 100 - (run ? j.rate / top * 100 : 0) + "%"; avg.i.style.width = 100 - (run ? Math.min(1, j.avg / top) * 100 : 0) + "%";
    const w = run ? j.workers.filter((x) => x.f) : [], f = w.length ? w[0].f + (w.length > 1 ? `, and ${w.length - 1} more` : "") : run && !j.counted ? "Counting files" : " "; if (file.textContent !== f) { file.textContent = f; const d = file.parentNode.clientWidth - file.scrollWidth; file.classList.toggle("far", d < 0); file.style.setProperty("--d", d + "px"); }
    why.classList.toggle("fine", j.state === "Completed" && !zero); put(why, over ? [verdict(j), j.deleted && !zero && `${FC.num(j.deleted)} extra removed`, j.left && `${FC.num(j.left)} links left out`].filter(Boolean).join(", ") : /waiting for it/.test(j.message || "") ? j.message : "");
    if (over && j.failed) FC.watch(j); const bad = over ? j.errors.slice(0, 3) : [], ek = bad.map((e) => e.p + e.k).join() + j.failed; if (errs.dataset.k !== ek) { errs.dataset.k = ek; errs.replaceChildren(...bad.map((e) => h4("li", { title: `${e.p}\n${e.m}` }, h4("b", {}, FC.leaf(e.p || "")), h4("small", {}, e.k))), ...(bad.length && j.failed > bad.length ? [h4("li", {}, h4("small", {}, `and ${FC.num(j.failed - bad.length)} more`))] : [])); }
    const did = j.taken + j.skipped; g.a("Files", over && j.state === "Completed" ? FC.num(did) : j.counted ? `${FC.num(did)} of ${FC.num(j.files)}` : `${FC.num(did)} so far`);
    g.b("Data", over && j.state === "Completed" ? FC.bytes(j.done) : j.counted ? `${FC.bytes(j.done)} of ${FC.bytes(j.size)}` : FC.bytes(j.done));
    g.c(over ? "It took" : "Time left", over ? FC.dur(j.secs) : run ? (j.eta != null ? FC.dur(j.eta) : "Working it out") : FC.STATE[j.state]); g.d(over ? "Ended at" : "Ready at", over ? (j.t1 ? clock(j.t1) : "") : run && j.eta != null ? clock(Date.now() + j.eta * 1000) : "");
  } };
};
const openMain = (id) => (FC.inApp ? FC.host("main", { id }) : window.opener ? window.opener.focus() : window.open("index.html"));
const only = new URLSearchParams(location.search).get("job"); let tall = 0; const tidy4 = h4("button", { id: "tidy", onclick: () => clear4(FC.jobs.filter((j) => seen4.has(j.id) && over4(j))) }, "Clear all that ended"); const state4 = new Map();
const paint1 = () => {
  const j = FC.jobs.find((x) => x.id === only); let c = cards.get(only); $m("#none")?.remove();
  if (!j) { c?.el.remove(); cards.delete(only); document.title = "DubDeck"; $m("#list").append(h4("p", { id: "none" }, "This job is no longer in the list.")); return; }
  if (!c) { cards.set(only, c = card(j)); $m("#list").append(c.el); } const ended = LIVE4.includes(state4.get(only)) && ENDED.includes(j.state); state4.set(only, j.state); if (ended) c.rang(); c.paint(j, true);
  put($m("#sum"), FC.STATE[j.state] || "DubDeck"); document.title = `${Math.floor(FC.pct(j))}% · ${j.name}`; // the taskbar shows the title
};
const paint4 = () => {
  const live4 = FC.jobs.filter((j) => LIVE4.includes(j.state)), on = [...live4, ...FC.jobs.filter((j) => j.state === "Queued").slice(0, 3)]; on.forEach((j) => seen4.add(j.id));
  // a job that was under way a moment ago and has now ended by itself
  const fresh = FC.jobs.filter((j) => LIVE4.includes(state4.get(j.id)) && ENDED.includes(j.state)); FC.jobs.forEach((j) => state4.set(j.id, j.state)); if (fresh.some((j) => j.id === pick)) pick = null;
  const ended = FC.jobs.filter((j) => !on.includes(j) && seen4.has(j.id)).sort((a, b) => String(b.t1 || "").localeCompare(String(a.t1 || ""))).slice(0, 3), news = (j) => j.t1 && Date.now() - new Date(j.t1) < 2e4;
  const list = [...ended.filter(news), ...on, ...ended.filter((j) => !news(j))].sort((a, b) => (b.id === pick) - (a.id === pick)), wait = FC.jobs.filter((j) => j.state === "Queued").length;
  for (const [id, c] of cards) if (!list.some((j) => j.id === id)) { c.el.remove(); cards.delete(id); }
  list.forEach((j, i) => { let c = cards.get(j.id); if (!c) cards.set(j.id, c = card(j)); if (fresh.includes(j)) c.rang(); c.paint(j, i === 0); const at = $m("#list").querySelectorAll(":scope>.m")[i]; if (at !== c.el) $m("#list").insertBefore(c.el, at || null); });
  if (ended.length > 1) $m("#list").append(tidy4); else tidy4.remove(); $m("#none")?.remove(); if (!list.length) $m("#list").append(h4("p", { id: "none" }, wait ? `${wait} waiting to start.` : "Nothing is copying now."));
  const n = on.filter((j) => j.state === "Running"), bad = ended.some((j) => ["warn", "bad"].includes(FC.tone(j))); put($m("#sum"), n.length ? `${n.length} copying, ${n.reduce((a, j) => a + j.rate, 0).toFixed(0)} MB/s${wait ? `, ${wait} waiting` : ""}` : live4.length ? FC.STATE[live4[0].state] : wait ? `${wait} waiting` : bad ? "Look here" : ended.length && FC.tone(ended[0]) === "ok" ? "Done" : "DubDeck");
  if (fresh.length) { const s = $m("#side"); s.className = ""; void s.offsetWidth; s.className = "ring " + (fresh.some((j) => FC.tone(j) !== "ok") ? "bad" : "ok"); $m("#list").scrollTop = 0; FC.host("miniHop").catch(() => {}); }
  const need = Math.ceil($m("header").offsetHeight + $m("#list").scrollHeight + 4); if (need !== tall) { tall = need; FC.host("miniHeight", { height: need }).catch(() => {}); }
};
$m("#home").onclick = () => FC.host("miniHome"); $m("#open").onclick = () => openMain(); $m("#x").onclick = () => (FC.inApp ? FC.host("mini", { on: false }) : window.close());
if (only) { document.documentElement.dataset.only = ""; const grow = () => { document.body.style.zoom = Math.max(1, Math.min(2.4, innerWidth / 250)); }; addEventListener("resize", grow); grow(); }
// jobs that delete files are asked about in DubDeck itself
FC.ask = async (js) => { openMain(js[0].id); return false; };
if (!only) { const air = new BroadcastChannel("dubdeck"); air.onmessage = (e) => { if ("show" in e.data) choose(e.data.show); }; FC.ready.then(() => air.postMessage({ ask: true })); }
FC.ready.then(() => { const p = only ? paint1 : paint4; FC.on(p); p(); });
