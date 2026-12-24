/* DubDeck console: options, wording, file browser and the link to the copy engine.
   The page itself is console.js. Option names and job states match the C# records. */
// colours first, so the window never flashes in the wrong theme while the engine wakes up
{ let f; try { f = JSON.parse(localStorage.getItem("dubdeck.console") || "{}").finish; } catch { /* private window */ } document.documentElement.dataset.finish = f || "enamel"; }
const FC = (() => {
  // ------------------------------------------------------------ dom + format
  const h = (tag, a, ...kids) => {
    const e = document.createElement(tag);
    for (const [k, v] of Object.entries(a || {})) {
      if (/^aria-/.test(k)) { e.setAttribute(k, String(v)); continue; }
      if (v == null || v === false) continue;
      if (k.startsWith("on")) e.addEventListener(k.slice(2), v);
      else if (k === "class") e.className = v;
      else if (k === "style") e.style.cssText = v;
      else e.setAttribute(k, v === true ? "" : v);
    }
    e.append(...kids.flat(9).filter((x) => x != null && x !== false));
    return e;
  };
  const $ = (s, r = document) => r.querySelector(s);
  const bytes = (n) => { const u = ["B", "KB", "MB", "GB", "TB"]; let i = 0; while (n >= 1024 && i < 4) { n /= 1024; i++; } return `${n >= 100 || i < 2 ? n.toFixed(0) : n.toFixed(1)} ${u[i]}`; };
  const num = (n) => Math.round(n).toLocaleString("en-IE");
  const dur = (s) => { s = Math.max(0, Math.round(s)); return s >= 3600 ? `${Math.floor(s / 3600)} h ${Math.floor(s % 3600 / 60)} min` : s >= 60 ? `${Math.floor(s / 60)} min ${s % 60} s` : `${s} s`; };
  // long names lose their middle, not their end: the end tells two of them apart
  const mid = (s, n) => (s.length <= n ? s : s.slice(0, Math.ceil(n * .45)) + "…" + s.slice(s.length - Math.floor(n * .55) + 1));
  const leaf = (p) => p.replace(/[\\/]+$/, "").split(/[\\/]/).pop() || p;
  const clone = (x) => JSON.parse(JSON.stringify(x));
  const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);

  const ymd = (x) => { const d = new Date(x); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, "0")}-${String(d.getDate()).padStart(2, "0")}`; };
  // ------------------------------------------------------------ options
  // c: section inside the group. l: name. d: what it does. o: ready choices [value, label, explanation].
  // x: exact value next to the choices ("date", "size", or the unit). off(o): reason the option has no effect right now.
  const MB = 1048576, GB = 1024 * MB, onOff = (on, off) => [[true, on], [false, off]];
  const needAdapt = (o) => !o.adaptiveConcurrency && "Only used when “When the PC gets busy” is on Slow down.";
  const KINDS = { Photos: ["*.jpg", "*.jpeg", "*.png", "*.heic", "*.nef", "*.cr3"], Videos: ["*.mp4", "*.mov", "*.mkv", "*.avi"], Music: ["*.mp3", "*.flac", "*.m4a", "*.wav"], Documents: ["*.pdf", "*.doc*", "*.xls*", "*.ppt*", "*.txt"] };
  const OPT = {
    mirror: { g: "action", c: "Deleting", t: "tog", l: "Extra files in the destination", d: "Files that are not in the source. Delete makes both sides the same. DubDeck refuses if the source is empty or cannot be read.", o: [[false, "Leave them"], [true, "Delete them"]], risk: 1 },
    moveFiles: { g: "action", c: "Deleting", t: "tog", l: "Originals, after copying", d: "Delete frees up space. An original only goes after its copy has succeeded.", o: [[false, "Keep them"], [true, "Delete them"]], risk: 1 },
    dryRun: { g: "action", c: "Rehearse", t: "tog", l: "What Start does", d: "A dry run shows what would happen. Nothing is written or deleted.", o: [[false, "Really copy"], [true, "Dry run only"]], off: (o) => o.checkOnly && "Not used while Start only checks." },
    checkOnly: { g: "action", c: "Rehearse", t: "tog", l: "Check a copy you already have", d: "Reads both sides completely and lists every file that is missing or different. Nothing is written.", o: [[false, "No, copy"], [true, "Only check"]] },

    include: { g: "what", c: "By name", t: "tags", l: "Take only these files", d: "Nothing chosen means every file. A star stands for any name: *.jpg is every file that ends in .jpg.", none: "Every file", o: Object.entries(KINDS).map(([l, v]) => [v, l]), ph: "Add your own, like *.jpg" },
    exclude: { g: "what", c: "By name", t: "tags", l: "Leave out these files", d: "These never come along, even if you chose their kind above.", none: "None", o: [[["*.tmp", "~$*"], "Temporary files"], [["Thumbs.db", "desktop.ini"], "Thumbnail files"], [["._*", ".DS_Store"], "Mac leftovers"]], ph: "Add your own, like *.bak" },
    excludeDirectories: { g: "what", c: "By name", t: "tags", l: "Leave out these folders", d: "Skipped wherever they are, with everything in them.", none: "None", o: [[["System Volume Information", "$RECYCLE.BIN"], "Windows system folders"], [["@eaDir", "#recycle", "#snapshot", "@tmp", ".SynologyWorkingDirectory", "@sharesnap"], "NAS junk"], [["node_modules"], "Code packages"]], ph: "Add your own, like Cache" },
    modifiedWithinDays: { g: "what", c: "By date and size", t: "num", l: "Changed in the last", min: 1, max: 36500, d: "Counted back from the moment each run starts, so a scheduled job keeps up.", o: [[null, "Any time"], [7, "7 days"], [30, "30 days"], [365, "1 year"]], x: "days" },
    modifiedOverDays: { g: "what", c: "By date and size", t: "num", l: "Not changed for", min: 1, max: 36500, d: "Newer files stay behind. Handy to archive old work.", o: [[null, "Any time"], [365, "1 year"], [1826, "5 years"]], x: "days" },
    modifiedAfterUtc: { g: "what", c: "By date and size", t: "date", l: "Changed since", d: "A fixed date. Older files stay behind.", o: [[null, "Any date"], [new Date().getFullYear() + "-01-01", "This year"]], x: "date", off: (o) => o.modifiedWithinDays && "Not used: “Changed in the last” is set." },
    modifiedBeforeUtc: { g: "what", c: "By date and size", t: "date", l: "Not changed since", d: "A fixed date. Newer files stay behind.", o: [[null, "Any date"]], x: "date", off: (o) => o.modifiedOverDays && "Not used: “Not changed for” is set." },
    minSizeBytes: { g: "what", c: "By date and size", t: "size", l: "At least this big", d: "Smaller files stay behind.", o: [[null, "Any size"], [MB, "1 MB"], [100 * MB, "100 MB"], [GB, "1 GB"]], x: "size" },
    maxSizeBytes: { g: "what", c: "By date and size", t: "size", l: "At most this big", d: "Bigger files stay behind. FAT32 USB sticks refuse files of 4 GB or more.", o: [[null, "Any size"], [100 * MB, "100 MB"], [GB, "1 GB"], [4095 * MB, "Fits FAT32"]], x: "size" },
    excludeHidden: { g: "what", c: "Special files", t: "tog", l: "Hidden files", d: "Files that Windows hides in Explorer, often app settings.", o: [[false, "Take"], [true, "Leave out"]] },
    excludeSystem: { g: "what", c: "Special files", t: "tog", l: "System files", d: "Files that belong to Windows itself. Matters when you copy a whole Windows drive.", o: [[false, "Take"], [true, "Leave out"]] },
    copyEmptyDirectories: { g: "what", c: "Special files", t: "tog", l: "Empty folders", d: "Take keeps the folder tree the same shape.", o: onOff("Take", "Leave out") },
    followJunctions: { g: "what", c: "Special files", t: "tog", l: "Folder links", d: "A link points to a folder somewhere else. Taking what is inside copies that folder too, and can go round in circles.", o: [[false, "Leave out"], [true, "Take what is inside"]] },

    overwrite: { g: "exists", c: "The choice", t: "seg", l: "When the file is already there", d: "How DubDeck decides whether to copy it again.", o: [
      ["IfDifferent", "Replace if changed", "Compares size and date. Right for almost everything."],
      ["IfNewer", "Replace if newer", "Only replaces older copies. Good for backups you also edit."],
      ["Checksum", "Compare contents", "Reads both files. Slow, but catches changes that dates miss."],
      ["Always", "Always replace", "Copies everything again, changed or not."],
      ["Never", "Never replace", "Only adds files that are missing."],
      ["KeepBoth", "Keep both", "A different file with the same name arrives as “name (2)”. Nothing is overwritten."]] },
    timestampToleranceSeconds: { g: "exists", c: "Fine points", t: "num", l: "Dates count as equal within", min: 0, max: 3600, u: "s", d: "NAS and USB drives round times. 2 seconds covers them.", o: [[0, "Exact"], [2, "2 s"], [5, "5 s"], [60, "1 minute"]], x: "s", off: (o) => !["IfDifferent", "IfNewer"].includes(o.overwrite) && "Dates are not compared with this choice." },
    overwriteReadOnly: { g: "exists", c: "Fine points", t: "tog", l: "Read-only files", d: "Files marked read-only in the destination. Leave alone reports them as failed.", o: onOff("Replace", "Leave alone") },

    verify: { g: "verify", c: "The choice", t: "seg", l: "Check each copy", d: "Proof that what arrived is what was sent.", o: [
      ["None", "No check", "Fastest. Fine for things you can get again."],
      ["Quick", "Size and date", "Almost free. Catches cut-off copies."],
      ["Full", "Every byte", "Reads the copy back from the disk and compares. About twice the reading."]] },
    hash: { g: "verify", c: "Fine points", t: "seg", l: "How contents are compared", d: "Used when contents are compared.", o: [["XxHash128", "Fast (xxHash128)", "Very fast. The right choice for home use."], ["Sha256", "SHA-256", "Slower. For audits that ask for it."]], off: (o) => o.verify !== "Full" && o.overwrite !== "Checksum" && !o.checksumFile && !o.checkOnly && "Only used when every byte is checked." },
    checksumFile: { g: "verify", c: "Fine points", t: "tog", l: "Checksum list", d: "Leaves a list in the destination with the fingerprint of every file, so you or someone else can check them years later. Tools like sha256sum read it.", o: [[false, "No list"], [true, "Leave a list"]] },
    detectSourceChanges: { g: "verify", c: "Fine points", t: "tog", l: "File edited during the copy", d: "A file that changes while it is being copied may arrive mixed up.", o: onOff("Copy it again", "Ignore") },

    threads: { g: "speed", c: "Speed", t: "num", l: "Files at the same time", min: 1, max: 64, d: "More helps with many small files. A NAS or a spinning disk likes 4 or fewer.", o: [[2, "2"], [4, "4"], [16, "16"], [32, "32"]], x: "files" },
    bandwidthLimitMBps: { g: "speed", c: "Speed", t: "num", l: "Speed limit", min: 0, max: 10000, step: 5, u: "MB/s", zero: "No limit", d: "Leaves room for others on the network. You can change it while copying.", o: [[0, "No limit"], [20, "20 MB/s"], [50, "50 MB/s"], [100, "100 MB/s"]], x: "MB/s" },
    adaptiveConcurrency: { g: "speed", c: "Being kind to the PC", t: "tog", l: "When the PC gets busy", d: "Slow down eases off at the two limits below, and speeds up again when the PC is idle.", o: onOff("Slow down", "Keep going") },
    priority: { g: "speed", c: "Being kind to the PC", t: "seg", l: "Who goes first", d: "How much the PC favours this copy.", o: [["Normal", "Same as other apps", "Shares the PC equally with your other apps."], ["Low", "Low", "Gives way to what you are doing."], ["Background", "Background", "Only uses what is left over."]] },
    cpuCeilingPercent: { g: "speed", c: "Being kind to the PC", t: "num", l: "Processor limit", min: 10, max: 100, u: "%", d: "Slows down above this load.", o: [[40, "40%"], [60, "60%"], [85, "85%"], [95, "95%"]], x: "%", off: needAdapt },
    minFreeMemoryMB: { g: "speed", c: "Being kind to the PC", t: "num", l: "Memory to keep free", min: 0, max: 16384, u: "MB", d: "Slows down when less than this is left.", o: [[512, "512 MB"], [1024, "1 GB"], [2048, "2 GB"], [4096, "4 GB"]], x: "MB", off: needAdapt },
    memoryBudgetMB: { g: "speed", c: "For experts", t: "num", l: "Memory DubDeck may use", min: 32, max: 8192, u: "MB", d: "Room for the parts of files that are on their way.", o: [[128, "128 MB"], [256, "256 MB"], [512, "512 MB"], [1024, "1 GB"]], x: "MB" },
    directoryThreads: { g: "speed", c: "For experts", t: "num", l: "Folders read at the same time", min: 1, max: 32, d: "More makes counting the files faster.", o: [[1, "1"], [4, "4"], [8, "8"], [16, "16"]], x: "folders" },
    chunkSizeKB: { g: "speed", c: "For experts", t: "seg", l: "Size of each piece", d: "Files travel in pieces. Bigger pieces suit big files.", o: [[256, "256 KB"], [1024, "1 MB"], [4096, "4 MB"], [16384, "16 MB"]] },
    pipelineDepth: { g: "speed", c: "For experts", t: "num", l: "Pieces read ahead", min: 2, max: 16, d: "Helps when one side is much faster than the other.", o: [[2, "2"], [4, "4"], [6, "6"], [8, "8"]], x: "pieces" },
    largeFileThresholdMB: { g: "speed", c: "For experts", t: "num", l: "A file is large from", min: 16, max: 4096, u: "MB", d: "Large files skip the Windows cache and can continue halfway after a stop.", o: [[64, "64 MB"], [256, "256 MB"], [1024, "1 GB"]], x: "MB" },
    cache: { g: "speed", c: "For experts", t: "seg", l: "Windows file cache", d: "Windows keeps copied data in memory for a while.", o: [["Auto", "Automatic", "Skips the cache for large files, so the PC stays quick."], ["Buffered", "Always use", "Can be faster, uses more memory."], ["WriteThrough", "Never use", "Data goes straight to disk."]] },

    retries: { g: "safety", c: "When a file fails", t: "num", l: "Try again", min: 0, max: 100, u: "times", d: "A sleepy NAS may need 20 tries. A disk in this PC needs 5. A file that another program has open gets 5 tries, and one more pass at the end.", o: [[0, "Never"], [3, "3 times"], [5, "5 times"], [20, "20 times"]], x: "times" },
    retryDelayMs: { g: "safety", c: "When a file fails", t: "num", l: "Wait before trying again", min: 0, max: 60000, u: "ms", d: "Doubles after each try, up to 30 seconds.", o: [[0, "No wait"], [500, "Half a second"], [2000, "2 seconds"], [5000, "5 seconds"]], x: "ms" },
    copyOpenFiles: { g: "safety", c: "When a file fails", t: "tog", l: "Files open in other programs", d: "Reads them from a shadow copy, a frozen picture of the disk. Works for disks in this PC, with DubDeck started as administrator (see Settings).", o: [[true, "Copy anyway"], [false, "Report them"]] },
    resumePartial: { g: "safety", c: "When the copy stops halfway", t: "tog", l: "Half-copied large files", d: "Continue picks up where the file stopped, even after a restart.", o: onOff("Continue", "Start over") },
    atomicWrite: { g: "safety", c: "When the copy stops halfway", t: "tog", l: "Name of an unfinished file", d: "With a temporary name, a half file never looks like a good one. It gets its own name when it is complete.", o: onOff("Temporary name", "Own name"), off: (o) => o.moveFiles && "Always a temporary name when originals are deleted." },

    copyTimestamps: { g: "keep", c: "Dates", t: "tog", l: "File dates", d: "Keep means photos stay in the right order.", o: onOff("Keep", "Use today") },
    copyDirectoryTimestamps: { g: "keep", c: "Dates", t: "tog", l: "Folder dates", d: "The same, for folders.", o: onOff("Keep", "Use today") },
    copyAttributes: { g: "keep", c: "Marks and rights", t: "tog", l: "Marks", d: "Read-only, hidden, system and archive.", o: onOff("Keep", "Drop") },
    copyAcls: { g: "keep", c: "Marks and rights", t: "tog", l: "Windows permissions", d: "Who may open each file. For another Windows disk or a Windows server; most NAS boxes have their own rules.", o: onOff("Keep", "Drop") },
    copyOwner: { g: "keep", c: "Marks and rights", t: "tog", l: "Owner and audit rules", d: "Who owns each file, and what Windows writes in its security log. Needs DubDeck started as administrator (see Settings).", o: onOff("Keep", "Drop"), off: (o) => !o.copyAcls && "Only with Windows permissions." },
  };
  // a value in words, the same everywhere
  const words = (k, v) => {
    const s = OPT[k]; if (s.t === "tags") { if (!v.length) return s.none; let rest = v; const on = s.o.filter(([t]) => t.every((x) => v.includes(x))); on.forEach(([t]) => { rest = rest.filter((x) => !t.includes(x)); }); return [...on.map((x) => x[1]), ...rest].join(", "); }
    if (s.t === "date" && v) return v.split("-").reverse().join("/"); // the date itself: "last 7 days" would be wrong next week
    const p = s.o.find((x) => x[0] === v); return p ? p[1] : v == null ? "Any" : s.t === "size" ? bytes(v) : `${num(v)}${s.x ? (s.x === "%" ? "" : " ") + s.x : ""}`;
  };
  const GROUPS = {
    action: ["Action", "Copy, move or mirror"], what: ["Filter", "Which files to take"], exists: ["Compare", "Files that are already there"],
    speed: ["Pace", "How hard to push"], verify: ["Check", "Proof it arrived intact"], safety: ["Retry", "When something goes wrong"], keep: ["Keep", "What travels with each file"],
  };
  const inGroup = (g) => Object.keys(OPT).filter((k) => OPT[k].g === g);

  // ------------------------------------------------------------ modes: the engine owns the values, this is how we describe them
  const USE = { nas: "To or from a NAS. Four files at a time, very patient.", balanced: "Everyday copies between disks in this PC.", fast: "SSD to SSD, when time matters most.", verified: "Things you cannot lose. Every byte is checked.", gentle: "While you work or play. Slow and quiet.", mirror: "Make the destination identical. Deletes extras.", move: "Free up space. Originals go after proof.", backup: "Keep dates and permissions, newer files only." };
  const PRESETS = [];
  const preset = (id) => PRESETS.find((p) => p.id === id) || PRESETS[0];
  const changed = (o, id) => { const p = preset(id); return Object.keys(OPT).filter((k) => !same(o[k], p.options[k])); };

  // ------------------------------------------------------------ say it in words
  const optName = (k, v) => (OPT[k].o.find((x) => x[0] === v) || [])[1];
  const filterCount = (o) => o.include.length + o.exclude.length + (o.minSizeBytes ? 1 : 0) + (o.maxSizeBytes ? 1 : 0) + (o.modifiedAfterUtc || o.modifiedWithinDays ? 1 : 0) + (o.modifiedBeforeUtc || o.modifiedOverDays ? 1 : 0) + (o.excludeHidden ? 1 : 0) + (o.excludeSystem ? 1 : 0);
  const say = {
    action: (o) => (o.mirror && o.moveFiles ? "Move and mirror" : o.mirror ? "Mirror" : o.moveFiles ? "Move" : "Copy"),
    // every rule by name: a forgotten rule is how files go missing
    what: (o) => {
      const w = (k) => words(k, o[k]).toLowerCase(), usual = [...new Set(PRESETS.flatMap((p) => (p.own ? [] : p.options.excludeDirectories)))], dirs = o.excludeDirectories.filter((x) => !usual.includes(x)), r = [];
      if (o.modifiedWithinDays) r.push(`changed in the last ${w("modifiedWithinDays")}`); else if (o.modifiedAfterUtc) r.push(`changed since ${w("modifiedAfterUtc")}`);
      if (o.modifiedOverDays) r.push(`not changed for ${w("modifiedOverDays")}`); else if (o.modifiedBeforeUtc) r.push(`not changed since ${w("modifiedBeforeUtc")}`);
      if (o.minSizeBytes) r.push(`of at least ${words("minSizeBytes", o.minSizeBytes)}`); if (o.maxSizeBytes) r.push(`of at most ${words("maxSizeBytes", o.maxSizeBytes).replace("Fits FAT32", "4 GB")}`);
      const no = [o.exclude.length && w("exclude"), o.excludeHidden && "hidden files", o.excludeSystem && "system files", dirs.length && `the folders ${dirs.join(", ")}`].filter(Boolean);
      return [o.include.length ? `only ${words("include", o.include)}` : r.length ? "only files" : "everything", ...(r.length ? [r.join(" and ")] : [])].join(" ") + (no.length ? `, without ${no.join(" and ")}` : "");
    },
    exists: (o) => ({ IfDifferent: "replace it if it changed", IfNewer: "replace it if mine is newer", Checksum: "compare the contents", Always: "always replace it", Never: "leave it alone", KeepBoth: "keep both" })[o.overwrite],
    verify: (o) => ({ None: "skip the check", Quick: "check size and date", Full: "check every byte" })[o.verify],
    speed: (o) => `${o.threads} file${o.threads > 1 ? "s" : ""} at a time${o.bandwidthLimitMBps ? `, up to ${o.bandwidthLimitMBps} MB/s` : ""}`,
    safety: (o) => (o.retries ? `try ${o.retries} more time${o.retries > 1 ? "s" : ""}` : "skip it"),
    keep: (o) => [o.copyTimestamps && "dates", o.copyAttributes && "attributes", o.copyAcls && (o.copyOwner ? "permissions and owner" : "permissions")].filter(Boolean).join(", ") || "contents only",
  };
  const advice = (o, src, dst) => {
    const net = [src, dst].some((p) => /^\\\\/.test(p || "")), a = [];
    if (o.checkOnly) return a; if (o.moveFiles && o.verify !== "Full") a.push({ risk: 1, t: "Originals will be deleted without a full check.", fix: "Check every byte", set: { verify: "Full" } });
    if (o.mirror && !o.dryRun) a.push({ risk: 1, t: "Extra files in the destination will be deleted.", fix: "Dry run first", dry: 1 });
    if (net && o.threads > 8) a.push({ t: `${o.threads} files at a time is a lot for a NAS.`, fix: "Use 4", set: { threads: 4 } });
    if (net && o.retries < 10) a.push({ t: "Network drives drop out now and then.", fix: "Try 20 times", set: { retries: 20 } });
    return a;
  };

  const clock = (d) => d.toLocaleTimeString("en-IE", { hour: "2-digit", minute: "2-digit" }), when = (d) => d.toLocaleDateString("en-IE", { day: "numeric", month: "short" }) + ", " + clock(d);
  // ------------------------------------------------------------ the way to the engine
  // Windows app: JSON messages to the engine in the same process. Browser: HTTP and server-sent events.
  const wv = window.chrome && window.chrome.webview, inApp = !!(wv && typeof wv.postMessage === "function"), store = inApp && new URLSearchParams(location.search).has("store");
  if (store) { delete OPT.copyOpenFiles; delete OPT.copyOwner; } // both need administrator rights, and a Store program cannot get them
  const keyBox = { get: () => { try { return localStorage.getItem("dubdeck.apiKey") || ""; } catch { return ""; } }, set: (k) => { try { localStorage.setItem("dubdeck.apiKey", k); } catch { /* private window */ } } };
  const waiting = new Map(); let seq = 0;
  const rpc = (method, params) => new Promise((ok, no) => { const id = ++seq; waiting.set(id, [ok, no]); wv.postMessage(JSON.stringify({ id, method, params: params || {} })); });
  const http = async (method, url, body) => {
    const k = keyBox.get(), r = await fetch(url, { method, headers: { ...(k && { "X-Api-Key": k }), ...(body !== undefined && { "Content-Type": "application/json" }) }, body: body === undefined ? undefined : JSON.stringify(body) });
    if (!r.ok) { let m = r.statusText; try { m = (await r.json()).error || m; } catch { /* no details */ } throw Object.assign(new Error(m || `Error ${r.status}`), { status: r.status }); }
    const t = await r.text(); return t ? JSON.parse(t) : undefined;
  };
  const q = encodeURIComponent, api = {
    presets: () => (inApp ? rpc("presets.list") : http("GET", "/api/presets")),
    savePreset: (p) => (inApp ? rpc("presets.save", p) : http("POST", "/api/presets", p)),
    deletePreset: (id) => (inApp ? rpc("presets.delete", { id }) : http("DELETE", `/api/presets/${id}`)),
    jobs: () => (inApp ? rpc("jobs.list") : http("GET", "/api/jobs")),
    create: (definition, schedule, start) => (inApp ? rpc("jobs.create", { definition, schedule, start }) : http("POST", "/api/jobs", { definition, schedule, start })),
    update: (id, definition, schedule) => (inApp ? rpc("jobs.update", { id, definition, schedule }) : http("PUT", `/api/jobs/${id}`, { definition, schedule, start: false })),
    remove: (id) => (inApp ? rpc("jobs.remove", { id }) : http("DELETE", `/api/jobs/${id}`)),
    history: () => (inApp ? rpc("jobs.history") : http("GET", "/api/jobs/history")),
    clear: () => (inApp ? rpc("jobs.clear") : http("POST", "/api/jobs/clear")),
    clone: (id) => (inApp ? rpc("jobs.clone", { id }) : http("POST", `/api/jobs/${id}/clone`)),
    action: (id, a) => (inApp ? rpc(`jobs.${a}`, { id }) : http("POST", `/api/jobs/${id}/${a}`)),
    tune: (id, t) => (inApp ? rpc("jobs.tune", { id, ...t }) : http("POST", `/api/jobs/${id}/tune`, t)),
    log: (id, level, max) => (inApp ? rpc("jobs.log", { id, level, max }) : http("GET", `/api/jobs/${id}/log?max=${max}&level=${level}`)),
    errors: (id) => (inApp ? rpc("jobs.errors", { id }) : http("GET", `/api/jobs/${id}/errors`)),
    system: () => (inApp ? rpc("system") : http("GET", "/api/system")),
    fs: (path) => (inApp ? rpc("fs", { path }) : http("GET", `/api/fs?path=${q(path)}`)),
    size: (path) => (inApp ? rpc("fs.size", { path }) : http("GET", `/api/fs/size?path=${q(path)}`)),
    settings: () => (inApp ? rpc("settings.get") : http("GET", "/api/settings")),
    saveSettings: (s) => (inApp ? rpc("settings.save", s) : http("PUT", "/api/settings", s)),
    shutdown: (enabled) => (inApp ? rpc("system.shutdownWhenDone", { enabled }) : http("POST", "/api/system/shutdown-when-done", { enabled })),
  };
  const download = (name, text) => { const url = URL.createObjectURL(typeof text === "string" ? new Blob([text], { type: "text/csv;charset=utf-8" }) : text), a = h("a", { href: url, download: name }); document.body.append(a); a.click(); a.remove(); setTimeout(() => URL.revokeObjectURL(url), 2000); };

  // small messages at the bottom of the window
  const toast = (kind, text, label, fn) => {
    let box = $("#toasts"); if (!box) document.body.append(box = h("div", { id: "toasts", "aria-live": "polite" }));
    const el = h("div", { class: "toast " + kind }, h("span", {}, text), label && h("button", { onclick: () => { el.remove(); fn(); } }, label), h("button", { "aria-label": "Dismiss", onclick: () => el.remove() }, "×"));
    for (const x of [...box.children]) if (x.firstChild.textContent === text) x.remove(); while (box.children.length > 3) box.firstChild.remove(); box.append(el); setTimeout(() => el.remove(), kind === "bad" ? 12000 : 6000);
  };
  const guard = (f) => async (...a) => { try { return await f(...a); } catch (e) { toast("bad", e.message || String(e)); } };

  // ------------------------------------------------------------ paths and disks
  const subs = new Set(), dataSubs = new Set(), emit = () => subs.forEach((f) => f());
  let told = 0; const news = () => { clearTimeout(told); told = setTimeout(() => dataSubs.forEach((f) => f()), 30); }; // sizes or folders arrived
  const norm = (p) => (p || "").trim().replace(/\\+$/, "").toLowerCase(), under = (p, x) => norm(p).startsWith(norm(x) + "\\");
  const tidy = (p) => { p = p.trim().replace(/^"|"$/g, "").replace(/\//g, "\\"); return /^[a-z]:$/i.test(p) ? p + "\\" : /^[a-z]:\\$/i.test(p) ? p : p.replace(/\\+$/, ""); };
  const join = (a, b) => a.replace(/\\$/, "") + "\\" + b;
  const share = (p) => (/^\\\\[^\\]+\\[^\\]+/.exec(p || "") || [])[0];
  const isRoot = (p) => /^[a-z]:$/.test(norm(p)) || (!!share(p) && norm(share(p)) === norm(p));
  const DRIVES = [], KIND = { Fixed: "Disk in this PC", Removable: "USB drive", Network: "Network drive", CDRom: "Disc" }, HUES = ["#58b7ff", "#ffc22e", "#5ed39a", "#ff9d6b", "#c7b0ff", "#8fd6d0"];
  const addShare = (p) => { const s = share(p); if (!s || DRIVES.some((d) => norm(d.path) === norm(s))) return; DRIVES.push({ id: norm(s), path: s + "\\", name: leaf(s) + " on " + s.split("\\")[2], kind: "Network folder", ic: "N", hue: "#ff8fb8", total: 0, free: null }); };
  const driveOf = (p) => { if (!p) return undefined; addShare(p); return DRIVES.find((d) => norm(p) === norm(d.path) || under(p, d.path)); };
  const loadDrives = async () => {
    const LOCAL = (x) => (x.type === "Network" ? 2 : x.type === "Fixed" ? 0 : 1);
    for (const [i, x] of (await api.system()).drives.sort((a, b) => LOCAL(a) - LOCAL(b)).entries()) {
      const id = x.name[0].toUpperCase(), old = DRIVES.find((d) => d.id === id), net = x.type === "Network";
      const v = { id, path: x.name, name: `${x.label || KIND[x.type] || "Disk"} (${id}:)`, kind: KIND[x.type] || x.type, ic: net ? "N" : x.type === "Removable" ? "E" : i ? "D" : "C", hue: net ? "#ff8fb8" : HUES[i % HUES.length], total: x.total, free: x.free };
      if (old) Object.assign(old, v); else DRIVES.splice(DRIVES.filter((d) => d.id.length === 1).length, 0, v);
    }
    news();
  };
  // how big is it? Asked once per path; the page is told when the answer is in. Big trees answer "at least this much".
  const sizes = new Map(), fileSet = new Set(); let sizeAge = 0;
  const nodeAt = (p) => {
    if (!p) return null; const k = norm(p); let e = sizes.get(k);
    if (!e || (e.age !== sizeAge && !e.busy)) { e = Object.assign(e || { size: 0, files: 0 }, { busy: true, age: sizeAge }); sizes.set(k, e); api.size(p).then((r) => Object.assign(e, { size: r.size, files: r.files, dirs: r.dirs, part: !r.complete })).catch(() => { e.lost = true; }).finally(() => { e.busy = false; e.known = true; news(); }); }
    return e;
  };
  const measure = (ps) => ps.map(nodeAt).reduce((a, n) => ({ size: a.size + (n?.size || 0), files: a.files + (n?.files || 0), part: a.part || !!n?.part, busy: a.busy || !!(n && !n.known) }), { size: 0, files: 0, part: false, busy: false });
  const howMuch = (m) => (m.busy ? "Counting files…" : m.files ? `${m.part ? "More than " : ""}${num(m.files)} file${m.files === 1 ? "" : "s"}, ${bytes(m.size)}` : "No files found");
  // folder listings
  const lists = new Map(), list = async (p, again) => { const k = norm(p); if (again || !lists.has(k)) { const r = await api.fs(p); r.entries.forEach((e) => { if (!e.isDir) fileSet.add(norm(e.path)); }); lists.set(k, r.entries); } return lists.get(k); };
  const kindOf = async (p) => { try { await list(p, true); return "dir"; } catch { const r = await api.size(p).catch(() => null); if (r && r.files === 1 && !r.dirs) { fileSet.add(norm(p)); return "file"; } throw new Error(`Cannot find ${p}`); } };
  // where a copy without a chosen folder lands: the next free copy-job-N
  const autoBase = (src, dst) => (dst && isRoot(dst) ? dst : driveOf(src)?.path), asked = new Set();
  const autoDest = (src, dst) => {
    const base = autoBase(src, dst); if (!base) return ""; const k = norm(base); if (!lists.has(k) && !asked.has(k)) { asked.add(k); list(base).then(news, () => {}); }
    const used = new Set([...jobs.map((j) => norm(j.dst)), ...(lists.get(k) || []).map((e) => norm(e.path))]); let n = 1; while (used.has(norm(join(base, `copy-job-${n}`))) || jobs.some((j) => under(j.dst, join(base, `copy-job-${n}`)))) n++; return join(base, `copy-job-${n}`);
  };
  // The engine copies one source per job: a single folder's contents go straight into the destination,
  // several things each keep their own name inside it.
  const plan = (srcs, dst) => {
    if (srcs.length < 2) return srcs.map((src) => ({ src, dst, file: fileSet.has(norm(src)) }));
    const names = new Set(); return srcs.map((src) => { const file = fileSet.has(norm(src)), nm = isRoot(src) ? leaf(src).replace(":", "") : leaf(src); let n = 1; while (names.has(norm(n > 1 ? `${nm} (${n})` : nm))) n++; const mine = n > 1 ? `${nm} (${n})` : nm; names.add(norm(mine)); return { src, file, dst: file && n === 1 ? dst : join(dst, mine) }; });
  };
  const up = (p) => (isRoot(p) ? p : tidy(p.replace(/\\[^\\]+\\?$/, "")));
  const clash = (srcs, dst, o) => {
    if (o && o.mirror && !o.checkOnly) {
      if (o.moveFiles) return ["Mirror or Move, not both", "Move empties the source, and Mirror would then empty the destination. Switch one of them off."];
      if (o.overwrite === "KeepBoth") return ["Mirror or Keep both", "Mirror would remove the extra copies again. Choose another way to compare, or switch Mirror off."];
      for (const x of plan(srcs, dst)) if (under(x.src, x.dst)) return ["Mirror would delete the source", `${leaf(x.src)} is inside the destination. Choose another place at step 2, or switch Mirror off.`];
    }
    for (const x of plan(srcs, dst)) { if (norm(x.file ? up(x.src) : x.src) === norm(x.dst)) return x.file ? ["Already there", `${leaf(x.src)} is already in that folder. Choose another place at step 2.`] : ["Same folder twice", "From and To are the same. Choose another place at step 2."]; if (!x.file && under(x.dst, x.src)) return ["Folder inside itself", "To is inside the folder you are copying, so the copy would never end. Choose another place at step 2."]; } return null; };
  // one folder: its contents go straight into the destination, without a folder of its own name
  const loose = (srcs, dst) => srcs.length === 1 && !!dst && !fileSet.has(norm(srcs[0])) && !isRoot(srcs[0]) && norm(leaf(srcs[0])) !== norm(leaf(dst)) && !/^copy-job-\d+$/.test(leaf(dst));
  // what Mirror would remove at the top level, by name
  const extras = async (src, dst, o) => { const [a, b] = await Promise.all([list(src, true), list(dst, true).catch(() => [])]), has = new Set(a.map((e) => e.name.toLowerCase())), skip = new Set(o.excludeDirectories.map((x) => x.toLowerCase())); return b.filter((e) => !has.has(e.name.toLowerCase()) && !(e.isDir && skip.has(e.name.toLowerCase()))); };

  // ------------------------------------------------------------ jobs: what the engine says, kept in the same objects
  const jobs = [], past = [], sys = { cpu: 0, ram: 0 }, settings = { maxParallelJobs: 2, autoResumeOnStartup: true, shutdownWhenDone: false, notify: true, dataDir: "", apiKey: "" };
  const ACTIVE = ["Running", "Paused", "Queued", "Stopping"], gone = new Set(), active = (j) => ACTIVE.includes(j.state);
  // options on the page use null for "not set" and plain days for dates
  const fromApi = (o) => { const r = { ...o }; for (const k in OPT) { if (r[k] === undefined) r[k] = OPT[k].t === "tags" ? [] : null; if (OPT[k].t === "date" && r[k]) r[k] = ymd(r[k]); } return r; };
  const toApi = (o) => { const r = clone(o); for (const k in OPT) if (OPT[k].t === "date" && r[k]) { const [y, m, d] = r[k].split("-").map(Number); r[k] = new Date(y, m - 1, d).toISOString(); } return r; };
  const REPEAT = [[0, "Once"], [15, "Every 15 minutes"], [60, "Every hour"], [360, "Every 6 hours"], [1440, "Every day"], [10080, "Every week"]];
  const every = (n) => (REPEAT.find((x) => x[0] === n) || [0, `Every ${n} minutes`])[1];
  const mkSched = (start, repeat) => { const d = new Date(start), at = clock(d), days = Math.round((new Date(ymd(d) + "T00:00") - new Date(ymd(Date.now()) + "T00:00")) / 864e5); return { start: d.toISOString(), repeat, at, text: `${days === 0 ? "today at " + at : days === 1 ? "tomorrow at " + at : when(d)}${repeat ? ", then " + every(repeat).toLowerCase() : ""}` }; };
  const fromSched = (s) => (s && s.enabled && s.startAtUtc ? mkSched(s.startAtUtc, s.repeatMinutes || 0) : null), toSched = (s) => (s ? { enabled: true, startAtUtc: s.start, repeatMinutes: s.repeat || null } : null);
  const PH = { copy: "Copying", verify: "Checking", rehash: "Checking", compare: "Comparing", flush: "Finishing", retry: "Trying again" };
  const snap = (j, s) => {
    const was = j.state, on = ACTIVE.includes(s.state), again = j.t0 !== s.startedUtc; j.t0 = s.startedUtc; j.t1 = s.finishedUtc; // a short run can start and end between two looks
    Object.assign(j, { name: s.name, src: s.source, srcs: [s.source], dst: s.destination, state: s.state, message: s.message, size: s.stats.bytesFound, files: s.stats.filesFound, copied: s.stats.bytesCopied, done: s.stats.bytesProcessed, pc: s.percent, eta: s.etaSeconds ?? null, counted: s.stats.enumerationDone, rate: s.state === "Running" ? s.rateBps / MB : 0, avg: s.avgRateBps / MB, secs: s.elapsedSeconds, hist: s.rateHistory.map((x) => x / MB), limit: s.activeLimit, skipped: s.stats.filesSkipped, taken: s.stats.filesCopied, deleted: s.stats.filesDeleted, failed: s.errorCount, left: s.stats.leftOut || 0, freed: s.stats.bytesDeleted || 0, same: s.stats.filesVerified, retrying: s.isRetry,
      workers: s.workers.map((w) => ({ f: leaf(w.file), p: w.size ? w.done / w.size : 1, s: w.size / MB, phase: PH[w.phase] || "Copying" })) });
    if (on && j.o) { j.o.threads = s.threads; j.o.bandwidthLimitMBps = s.bandwidthLimitMBps; }
    return was !== s.state || again;
  };
  let later = 0;
  const view = (v, into = jobs) => {
    let j = into.find((x) => x.id === v.definition.id); const fresh = !j; if (fresh) j = { id: v.definition.id, errors: [], log: [], rev: 0, born: Date.now() };
    j.preset = v.definition.preset; j.o = fromApi(v.definition.options); j.schedule = fromSched(v.schedule); j.runs = (v.history || []).map((r) => ({ at: new Date(r.finishedUtc || r.startedUtc), state: r.state, bytes: r.bytesCopied, files: r.filesCopied, secs: r.seconds, failed: r.filesFailed, m: r.message }));
    // the run list is written just after a job ends: look once more if this answer came in between
    const end = v.snapshot.finishedUtc && !ACTIVE.includes(v.snapshot.state) ? +new Date(v.snapshot.finishedUtc) : 0; if (end > Date.now() - 6e4 && end > +(j.runs[0]?.at || 0)) { clearTimeout(later); later = setTimeout(() => load().catch(() => {}), 700); }
    snap(j, v.snapshot); j.rev++; if (fresh) into.push(j); return j;
  };
  let loading = null;
  const load = () => (loading ||= Promise.all([api.jobs(), api.history()]).then(([vs, old]) => { past.length = 0; old.forEach((v) => view(v, past)); const ids = vs.filter((v) => !gone.has(v.definition.id)).map((v) => view(v).id); for (let i = jobs.length; i--;) if (!ids.includes(jobs[i].id) && Date.now() - jobs[i].born > 3000) jobs.splice(i, 1); jobs.sort((a, b) => ids.indexOf(a.id) - ids.indexOf(b.id)); emit(); }).finally(() => { loading = null; }));
  const ended = (j, was) => {
    if (!["Running", "Stopping", "Paused"].includes(was)) return; sizeAge++; lists.clear(); asked.clear(); loadDrives().catch(() => {});
    if (FC.inView(j)) return; // the row itself already says so
    if (j.state === "Completed") toast("ok", `${j.name}: ${status(j)}`); else if (j.state === "CompletedWithErrors") toast("bad", `${j.name}: ${status(j)}`, "Look", () => FC.openJob(j)); else if (j.state === "Failed") toast("bad", `${j.name} failed. ${j.message || ""}`, "Look", () => FC.openJob(j));
  };
  const live = (data) => {
    if (data.system) { sys.cpu = data.system.cpuPercent; sys.ram = 100 * (1 - data.system.memoryAvailableMB / Math.max(1, data.system.memoryTotalMB)); }
    settings.shutdownWhenDone = !!data.shutdownWhenDone; let stale = false; const ids = new Set();
    for (const s of data.jobs) { if (gone.has(s.id)) { if (!ACTIVE.includes(s.state)) continue; gone.delete(s.id); } /* started again from another window */ ids.add(s.id); const j = jobs.find((x) => x.id === s.id); if (!j) { stale = true; continue; } const was = j.state; if (snap(j, s)) { stale = true; j.rev++; ended(j, was); } }
    if (jobs.some((j) => !ids.has(j.id) && Date.now() - j.born > 3000)) stale = true;
    if (stale) { load().catch(() => {}); } look(); emit();
    const n = jobs.filter((j) => j.state === "Running"); if (!("only" in document.documentElement.dataset)) document.title = n.length ? `${n.reduce((a, j) => a + j.rate, 0).toFixed(0)} MB/s · DubDeck` : "DubDeck";
  };
  // the open deck: its log and problems are fetched while you look at it
  let seen = null, seenAt = 0, seenRev = -1, busy = false, level = "Info";
  const look = async (now) => {
    const j = seen; if (!j || busy || (!now && ((!active(j) && seenRev === j.rev) || Date.now() - seenAt < 900))) return; busy = true; seenAt = Date.now(); const rev = j.rev;
    try {
      const [l, e] = await Promise.all([api.log(j.id, level, 300), j.failed || j.errors.length ? api.errors(j.id) : []]), a = l[l.length - 1], b = j.log[0];
      const log = l.map((x) => ({ at: new Date(x.timeUtc), lvl: x.level, m: x.message + (x.path ? ": " + x.path : "") })).reverse();
      if (log.length !== j.log.length || (a && b && (+new Date(a.timeUtc) !== +b.at || log[0].m !== b.m)) || e.length !== j.errors.length) { j.log = log; j.errors = e.map((x) => ({ p: x.path, k: WHY[x.kind] || x.kind, m: x.message.replace(/\.$/, ""), n: x.attempts, at: new Date(x.timeUtc) })); j.rec = (j.rec || 0) + 1; emit(); }
      seenRev = rev;
    } catch { /* the job is gone, or the server is away; the next tick tries again */ } finally { busy = false; }
  };
  const WHY = { Transient: "Busy or not reachable", Permanent: "Needs your help", SourceMissing: "Gone", DiskFull: "Disk full", Verify: "Copy differs", Cancelled: "Stopped" };
  const watch = (j) => { if (seen !== j) { seen = j; seenRev = -1; look(true); } };

  // jobs that delete files never start without a question. The page puts the question here.
  const deletes = (j) => (j.o.mirror || j.o.moveFiles) && !j.o.dryRun && !j.o.checkOnly;
  const sure = async (js) => { const x = js.filter(deletes); return !x.length || !FC.ask || await FC.ask(x); };
  const doing = (a) => guard(async (j) => { await api.action(j.id, a); await load(); });
  const act = {
    start: guard(async (j) => { if (!await sure([j])) return; await api.action(j.id, "start"); await load(); }), pause: doing("pause"), resume: doing("resume"), stop: doing("stop"), retry: doing("retry"),
    remove: guard(async (j) => { await api.action(j.id, "archive"); past.unshift(j); gone.add(j.id); const i = jobs.indexOf(j); if (i >= 0) jobs.splice(i, 1); emit(); }),
    clone: guard(async (j) => { const n = view(await api.clone(j.id)); jobs.unshift(jobs.splice(jobs.indexOf(n), 1)[0]); emit(); toast("ok", `Added “${n.name}”. It has not started.`); return n; }),
    again: guard(async (j) => { if (!await sure([j])) return false; gone.delete(j.id); await api.action(j.id, "start"); await load(); return true; }),
    putBack: guard(async (j) => { gone.delete(j.id); await api.action(j.id, "restore"); await load(); }),
    forget: guard(async (j) => { await api.remove(j.id); await load(); }),
    // whatever a crash, a restart or an error left undone
    unfinished: () => jobs.filter((j) => ["Interrupted", "Failed", "CompletedWithErrors"].includes(j.state)),
    runUnfinished: guard(async () => { if (!await sure(act.unfinished().filter((j) => j.state !== "CompletedWithErrors"))) return; for (const j of act.unfinished()) await api.action(j.id, j.state === "CompletedWithErrors" ? "retry" : "start"); await load(); }),
    // only jobs that are really done: saved, scheduled and failed ones stay
    clearFinished: guard(async () => { const n = (await api.clear()).cleared; await load(); if (n) toast("ok", `Moved ${n} finished job${n > 1 ? "s" : ""} to History.`, "Look", () => FC.openHistory()); else toast("ok", "No finished jobs to clear."); }),
    report: guard(async (j) => { if (inApp) { const r = await rpc("jobs.report", { id: j.id }); return toast("ok", r.opened ? "The report opens in Excel." : "The report is ready. Its folder is open."); } const r = await fetch(`/api/jobs/${j.id}/report.xlsx`, { headers: keyBox.get() ? { "X-Api-Key": keyBox.get() } : {} }); if (!r.ok) throw new Error("There is no report for this job yet. Run it once."); download(`dubdeck-${j.id}-report.xlsx`, await r.blob()); }),
    tune: guard((j, t) => api.tune(j.id, t)),
    folder: guard((j) => rpc("jobs.folder", { id: j.id })),
    window: guard(async (j) => { if (inApp) return rpc("window.detach", { id: j.id }); window.open(new URL("mini.html?job=" + encodeURIComponent(j.id), location.href), "dubdeck-" + j.id, "popup,width=300,height=330"); }),
  };
  // mode: start, dry or save. Returns the first job made. d.edit: change that job instead of adding one.
  const create = async (d, mode) => {
    if (!d.srcs.length) throw new Error("Choose what to copy first."); const dry = mode === "dry", check = mode === "check", o = toApi({ ...d.o, ...(dry && { dryRun: true }), ...(check && { checkOnly: true, dryRun: false, mirror: false, moveFiles: false }) });
    const kinds = await Promise.all(d.srcs.map(kindOf)); let dst = d.dst; if (!dst || isRoot(dst)) { const base = autoBase(d.srcs[0], dst); if (!base) throw new Error("Choose where it should go."); await list(base, true).catch(() => {}); dst = autoDest(d.srcs[0], d.dst); }
    const bad = clash(d.srcs, dst, o); if (bad) throw new Error(`${bad[0]}. ${bad[1]}`);
    if (kinds.includes("file") && o.mirror && d.srcs.length === 1) throw new Error("Mirror needs a folder. Choose a folder at step 1, or switch Mirror off.");
    const sched = dry || check ? null : toSched(d.schedule), run = mode !== "save" && !sched, all = plan(d.srcs, dst), made = [], known = PRESETS.some((p) => p.id === d.preset);
    for (const x of all) {
      const name = (d.name && all.length === 1 ? d.name : d.name ? `${d.name}, ${leaf(x.src)}` : leaf(x.src)), def = { name: (dry ? "Dry run: " : check ? "Check: " : "") + name, source: x.src, destination: x.dst, preset: known ? d.preset : null, options: o };
      if (d.edit && !dry && !check && all.length === 1) { const v = await api.update(d.edit, def, sched); if (run) await api.action(d.edit, "start"); made.push(view(v)); } else made.push(view(await api.create(def, sched, run)));
    }
    await load(); emit(); return made[0];
  };

  const pct = (j) => j.pc || 0, eta = (j) => j.eta;
  const STATE = { Idle: "Ready", Queued: "Waiting", Running: "Copying", Paused: "Paused", Stopping: "Stopping", Stopped: "Stopped", Completed: "Done", CompletedWithErrors: "Done, with problems", Failed: "Failed", Interrupted: "Interrupted" };
  const tone = (j) => ({ Running: "run", Paused: "hold", Queued: "hold", Stopping: "hold", Completed: "ok", CompletedWithErrors: "warn", Failed: "bad", Interrupted: "bad" })[j.state] || "idle";
  const files = (n) => `${num(n)} file${n === 1 ? "" : "s"}`;
  const result = (j) => (j.o.checkOnly ? j.message || "Checked" : j.o.dryRun ? `${j.deleted ? `Would DELETE ${files(j.deleted)} (${bytes(j.freed)}) in ${leaf(j.dst)}, and copy ${files(j.taken)}` : `Would copy ${files(j.taken)}${j.o.mirror ? ", and delete none" : ""}`}. This was a rehearsal` : [`${num(j.taken)} file${j.taken === 1 ? "" : "s"} ${j.o.moveFiles ? "moved" : "copied"}`, j.skipped && `${num(j.skipped)} unchanged`, j.deleted && `${num(j.deleted)} extra removed`, j.left && `${num(j.left)} links left out`, dur(j.secs)].filter(Boolean).join(", "));
  const status = (j) => (j.state === "Running" ? (/waiting for it/.test(j.message || "") ? j.message : j.eta != null ? `${dur(j.eta)} left` : j.counted ? (pct(j) > 97 ? "Almost there" : "Working out the time") : "Still counting files") : j.schedule && !active(j) ? `${j.state === "Idle" ? "" : (j.state === "Completed" ? "Done" : STATE[j.state]) + ". "}Next run ${j.schedule.text}` : j.state === "CompletedWithErrors" ? j.message || `${files(j.failed)} failed` : j.state === "Failed" ? j.message || "Failed" : j.state === "Completed" ? result(j) : j.state === "Interrupted" ? (j.done ? `Cut off at ${Math.floor(pct(j))}%` : "Cut off before it started") : STATE[j.state]);
  // which buttons make sense now: [action, label, primary]
  const buttons = (j) => ({ Running: [["pause", "Pause", 1], ["stop", "Stop"]], Paused: [["resume", "Resume", 1], ["stop", "Stop"]], Queued: [["stop", "Stop"]], Stopping: [], CompletedWithErrors: [["retry", "Retry failed", 1], ["start", "Run again"]], Completed: [["start", "Run again"]] })[j.state] || [["start", j.done && j.state !== "Failed" ? "Continue" : j.state === "Failed" ? "Try again" : "Run", 1]];

  // ------------------------------------------------------------ start: load everything once, then follow along
  const follow = () => {
    if (inApp) return; let away = false; const open = () => {
      const k = keyBox.get(), es = new EventSource("/api/events" + (k ? `?key=${q(k)}` : ""));
      es.onmessage = (e) => { if (away) { away = false; toast("ok", "Connected again."); load().catch(() => {}); } live(JSON.parse(e.data)); };
      es.onerror = () => { es.close(); if (!away) { away = true; toast("bad", "Lost contact with DubDeck. Trying again…"); } setTimeout(open, 2000); };
    }; open();
  };
  let early = null, taking = false;
  if (inApp) wv.addEventListener("message", (e) => { let m; try { m = typeof e.data === "string" ? JSON.parse(e.data) : e.data; } catch { return; } if (m.event === "bring") { m.data.forEach((x) => FC.bring?.(x.paths, x.to)); return; } if (m.event === "live") { if (m.data.inbox && FC.bring && !taking) { taking = true; rpc("inbox.take").then((l) => { for (const to of [false, true]) { const p = l.filter((x) => x.to === to).flatMap((x) => x.paths); if (p.length) FC.bring(p, to); } }).catch(() => {}).finally(() => { taking = false; }); } if (early === false) live(m.data); return; } const w = waiting.get(m.id); if (!w) return; waiting.delete(m.id); if (m.ok) w[0](m.result); else w[1](new Error(m.error || "That did not work")); });
  const readPresets = async () => { const l = (await api.presets()).map((p) => ({ id: p.id, name: p.name, use: USE[p.id] || p.description || "One of your own modes.", own: !USE[p.id], options: fromApi(p.options) })); PRESETS.splice(0, PRESETS.length, ...l); };
  const savePreset = async (name, options) => { const p = await api.savePreset({ id: "", name, description: "", icon: "sliders", options: toApi(options) }); await readPresets(); return p.id; };
  const dropPreset = async (id) => { await api.deletePreset(id); await readPresets(); };
  const askKey = () => { const i = h("input", { type: "password", "aria-label": "API key", placeholder: "Paste the key", autocomplete: "off" }); document.body.replaceChildren(h("form", { class: "keyask", onsubmit: (e) => { e.preventDefault(); keyBox.set(i.value.trim()); location.reload(); } }, h("h1", {}, "DubDeck"), h("p", {}, "This DubDeck asks for its key. It is in Settings on the PC where DubDeck runs. For a Windows service it is in the file settings.json in its data folder, which an administrator can open."), i, h("button", {}, "Connect"))); };
  const ready = (async () => {
    try { loadDrives().catch(() => {}); // sleeping network drives answer slowly: the page fills them in later
      await Promise.all([readPresets(), load(), api.settings().then((s) => Object.assign(settings, s))]); }
    catch (e) { if (e.status === 401) askKey(); else document.body.replaceChildren(h("div", { class: "keyask" }, h("h1", {}, "DubDeck"), h("p", {}, "The copy engine does not answer. " + e.message), h("button", { onclick: () => location.reload() }, "Try again"))); throw e; }
    early = false; follow();
  })();


  // ------------------------------------------------------------ controls
  // ctl(key, options, onChange, mode) -> a card. Mutates options[key]. mode() gives { name, options } to compare with.
  const ctl = (k, o, on, mode) => {
    const lever = (l, f) => h("button", { class: "lv", type: "button", onclick: f }, h("span", {}, l), h("i", {}, h("i"))), s = OPT[k], val = h("strong"), why = h("p"), was = h("span"), own = h("span", { class: "own1" }), tags = s.t === "tags", clamp = (n) => Math.max(s.min ?? 1, Math.min(s.max ?? Infinity, Math.round(n)));
    const put = (v) => { o[k] = v; on && on(k, v); paint(); }, all = (t) => t.every((x) => o[k].includes(x));
    const press = (v) => put(!tags ? v : all(v) ? o[k].filter((x) => !v.includes(x)) : [...new Set([...o[k], ...v])]);
    const none = tags && lever(s.none, () => put([])), bs = s.o.map(([v, l]) => lever(l, () => press(v)));
    const add = () => { const v = i.value.split(",").map((x) => x.trim()).filter(Boolean); if (v.length) { i.value = ""; put([...new Set([...o[k], ...v])]); } };
    const i = tags ? h("input", { type: "text", placeholder: s.ph, "aria-label": `${s.l}: add your own`, onkeydown: (e) => { if (e.key === "Enter" || e.key === ",") { e.preventDefault(); add(); } }, onblur: add })
      : s.x && h("input", { type: s.x === "date" ? "date" : "number", min: s.x === "date" ? null : s.min ?? 0, max: s.max, step: "any", "aria-label": `${s.l}: exact value`, onchange: () => { if (i.value) put(s.x === "date" ? i.value : clamp(s.x === "size" ? i.value * MB : +i.value)); else paint(); } });
    const back = h("div", { class: "bk" }, was, h("button", { type: "button", onclick: () => put(clone(mode().options[k])) }, "Put back"));
    const root = h("div", { class: "scard", "data-k": k }, h("div", { class: "hd" }, h("b", {}, s.l), val), why, h("div", { class: "ch", role: "group", "aria-label": s.l }, h("div", { class: "bank" }, none, bs), own, i && (tags ? i : h("label", {}, "or", i, s.x === "date" ? null : s.x === "size" ? "MB" : s.x))), back);
    const paint = () => {
      const v = o[k], off = s.off && s.off(o), m = mode(), mine = !same(v, m.options[k]), hit = !tags && s.o.some((x) => x[0] === v); val.textContent = val.title = words(k, v);
      bs.forEach((b, n) => b.setAttribute("aria-pressed", tags ? all(s.o[n][0]) : s.o[n][0] === v));
      if (tags) { none.setAttribute("aria-pressed", !v.length); const known = s.o.filter(([t]) => all(t)).flatMap((x) => x[0]); own.replaceChildren(...v.filter((x) => !known.includes(x)).map((x) => h("button", { type: "button", "aria-pressed": true, title: "Remove", onclick: () => put(o[k].filter((y) => y !== x)) }, x + " ×"))); }
      else if (i) { i.value = hit || v == null ? "" : s.x === "size" ? +(v / MB).toFixed(2) : v; i.classList.toggle("on", !hit); }
      why.textContent = off || [(!tags && (s.o.find((x) => x[0] === v) || [])[2]) || s.d].join(""); root.classList.toggle("is-off", !!off); root.classList.toggle("mine", mine); back.hidden = !mine; if (mine) was.textContent = `${m.name} uses “${words(k, m.options[k])}”.`;
      root.querySelectorAll(".ch button,.ch input").forEach((e) => { e.disabled = !!off; });
    };
    root.paint = paint; paint(); return root;
  };
  const icon = (file) => { const e = document.createElementNS("http://www.w3.org/2000/svg", "svg"); e.setAttribute("viewBox", "0 0 24 24"); e.setAttribute("class", "ic"); e.setAttribute("aria-hidden", "true"); e.innerHTML = file ? '<path d="M6 2h8l5 5v14a1 1 0 0 1-1 1H6a1 1 0 0 1-1-1V3a1 1 0 0 1 1-1z" opacity=".35"/><path d="M14 2l5 5h-5z"/>' : '<path d="M2 6a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2v9a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2z"/>'; return e; };
  // file browser. multi (source): tick any mix of folders and files, across drives. Otherwise: open the folder to copy into.
  const browser = ({ value, multi, on }) => {
    let sel = value.filter(Boolean), find = "", naming = false, at = "", items = [], state = "", turn = 0, root = null; const first = sel[0] || DRIVES[0]?.path || "C:\\";
    const has = (p) => sel.some((x) => norm(x) === norm(p)), inside = (p) => sel.some((x) => under(p, x)), part = (p) => sel.some((x) => under(x, p));
    const tell = () => on([...sel]), nice = (p) => (isRoot(p) ? driveOf(p)?.name || p : leaf(p));
    const toggle = (p) => { sel = has(p) ? sel.filter((x) => norm(x) !== norm(p)) : [...sel.filter((x) => !under(x, p)), p]; tell(); draw(); };
    const open = async (p, choose = true) => {
      const me = ++turn; at = p; find = ""; naming = false; items = []; state = "Opening…"; if (!multi && choose) { sel = [p]; tell(); } draw();
      try { const l = await list(p, true); if (me !== turn) return; items = l; state = ""; }
      catch (e) { if (me !== turn) return; state = /not found/i.test(e.message) ? (multi ? "This folder does not exist." : "This folder does not exist yet. It is made when the copy starts.") : /denied/i.test(e.message) ? "Windows does not let you look in here." : e.message; }
      draw();
    };
    const typed = h("input", { type: "text", class: "path", "aria-label": "Path", spellcheck: "false", placeholder: "Type or paste a path, then press Enter", onkeydown: async (e) => {
      if (e.key !== "Enter") return; e.preventDefault(); const v = tidy(typed.value); if (!v) return;
      if (/^\\\\[^\\]*$/.test(v)) { state = "Add the shared folder too, like \\\\nas\\media."; items = []; return draw(); } if (!/^([a-z]:\\|\\\\)/i.test(v)) { state = "Start with a drive or a network folder, like D:\\Photos or \\\\nas\\media."; items = []; return draw(); }
      if (multi && (await kindOf(v).catch(() => "")) === "file") { at = up(v); if (!has(v)) toggle(v); return open(up(v)); } open(v);
    } });
    const search = h("input", { type: "search", "aria-label": "Find in this folder", placeholder: "Find in this folder", oninput: () => { find = search.value; rowsDraw(); } });
    const places = h("div", { class: "drives" }), crumbs = h("nav", { class: "crumbs", "aria-label": "Folder path" }), whole = h("div"), rows = h("div", { class: "folders" }), foot = h("div", { class: "picked" });
    const box = (p, lock) => h("button", { type: "button", class: "tick" + (part(p) && !has(p) ? " some" : ""), role: "checkbox", disabled: lock, "aria-checked": has(p) || lock ? true : part(p) ? "mixed" : false, "aria-label": "Select " + leaf(p), onclick: () => toggle(p) });
    const date = (x) => new Date(x).toLocaleDateString("en-IE", { day: "numeric", month: "short", year: "numeric" });
    const rowsDraw = () => {
      const s = find.toLowerCase(), all = items.filter((k) => k.name.toLowerCase().includes(s)), top = all.slice(0, 400);
      rows.replaceChildren(...top.map((k) => { const p = k.path, file = !k.isDir, lock = multi && (has(at) || inside(p)), meta = [file && bytes(k.size || 0), k.modified && (file ? "" : "Changed ") + date(k.modified)].filter(Boolean).join(", ");
        return h("div", { class: "row" + (multi && (has(p) || lock) ? " on" : "") + (file && !multi ? " mute" : "") }, multi && box(p, lock), h("button", { type: "button", class: "pick", disabled: file && (!multi || lock), title: file ? k.name : "Open " + k.name, onclick: () => (file ? toggle(p) : open(p)) }, icon(file), h("span", {}, h("b", {}, k.name), h("small", {}, meta)), !file && h("i", { class: "go" }))); }));
      if (all.length > top.length) rows.append(h("p", { class: "none" }, `${num(all.length - top.length)} more. Type in the search box to find one.`));
      if (!all.length) rows.append(h("p", { class: "none" }, state || (find ? "Nothing here with that name." : "This folder is empty.")));
    };
    const total = () => {
      if (!multi) return; const m = measure(sel);
      foot.replaceChildren(h("p", {}, sel.length ? `${sel.length} selected: ${howMuch(m)}` : "Tick the box to take something. Press its name to look inside."), h("span", { class: "chips" }, sel.map((p) => h("button", { type: "button", title: "Remove " + p, onclick: () => toggle(p) }, nice(p), h("b", {}, "×"))), sel.length > 1 && h("button", { type: "button", class: "clr", onclick: () => { sel = []; tell(); draw(); } }, "Clear all")));
    };
    // the list is built anew after each press; the keyboard stays where it was
    const keyOf = (e) => e.getAttribute("aria-label") || e.title || e.textContent;
    const draw = () => { const e = document.activeElement, k = root?.contains(e) && e.matches("button") ? keyOf(e) : null; draw0(); if (k) ([...root.querySelectorAll("button")].find((b) => !b.disabled && keyOf(b) === k) || root.querySelector(".pick:not(:disabled)") || typed).focus(); };
    const draw0 = () => {
      typed.value = at; search.value = find; const here = driveOf(at);
      places.replaceChildren(...DRIVES.map((d) => h("button", { type: "button", title: d.path, "aria-pressed": here === d, onclick: () => open(d.path) }, h("b", {}, d.name), h("small", {}, d.free == null ? d.kind : `${bytes(d.free)} free`))));
      const parts = []; for (let p = at; p && parts.length < 40; p = up(p)) { parts.unshift(p); if (isRoot(p) || up(p) === p) break; }
      crumbs.replaceChildren(h("button", { type: "button", class: "back", disabled: isRoot(at), onclick: () => open(up(at)) }, "Up"), ...parts.map((p, i) => h("button", { type: "button", "aria-current": i === parts.length - 1 ? "location" : "false", onclick: () => open(p) }, nice(p))));
      const name = nice(at);
      if (multi) whole.replaceChildren(h("div", { class: "whole" }, box(at, inside(at)), h("span", {}, `Everything in ${name}`)));
      else if (naming) { const i = h("input", { type: "text", "aria-label": "New folder name", placeholder: "Folder name", onkeydown: (e) => { if (e.key === "Enter") { e.preventDefault(); make(); } if (e.key === "Escape") { e.stopPropagation(); e.preventDefault(); naming = false; draw(); } } }), make = () => { const v = i.value.trim().replace(/[\\/:*?"<>|]/g, "").replace(/[. ]+$/, ""); if (v) open(join(at, v)); }; whole.replaceChildren(h("div", { class: "whole" }, i, h("button", { type: "button", class: "mk", onclick: make }, "Use it"))); setTimeout(() => i.focus()); }
      else whole.replaceChildren(h("div", { class: "whole" }, h("span", {}, isRoot(at) ? `Copy into a new folder on ${name}` : `Copy into ${name}`), h("button", { type: "button", class: "mk", onclick: () => { naming = true; draw(); } }, "New folder")));
      rowsDraw(); total();
    };
    root = h("div", { class: "fs" }, places, typed, h("div", { class: "nav" }, crumbs, search), whole, rows, multi && foot);
    dataSubs.add(function f() { if (!root.isConnected) { if (root.dataset.was) dataSubs.delete(f); return; } root.dataset.was = 1; total(); });
    const start = tidy(first); (async () => { let file = false; if (multi && !isRoot(start)) file = true; await open(file ? up(start) : start, false); })();
    loadDrives().then(() => root.isConnected && draw(), () => {}); return root;
  };
  // job record: problems / log / past runs
  const record = (j, tab) => {
    if (tab === "errors") return j.errors.length ? h("div", {}, h("div", { class: "rtop" }, h("span", {}, j.o.checkOnly ? "These files are not the same on both sides. A normal copy brings them over; use “Compare contents” for the ones with different content." : "Fix the cause, then press Retry failed."), h("button", { class: "sv", onclick: () => saveErrors(j) }, "Save as a list")), h("ul", { class: "errs" }, j.errors.slice(0, 300).map((e) => h("li", {}, h("b", {}, e.k), h("span", {}, e.p), h("small", {}, `${e.m}. Tried ${e.n} time${e.n === 1 ? "" : "s"}.`))))) : h("p", { class: "none" }, j.failed ? "DubDeck was restarted since, so the list is gone. The log still has it. Run again to try those files." : j.state === "Failed" ? j.message : "No problems.");
    if (tab === "log") return h("div", {}, h("div", { class: "rtop" }, h("span", {}, "Newest first"), h("div", { class: "tb", role: "group", "aria-label": "Show in the log" }, [["Debug", "Everything"], ["Info", "Normal"], ["Warn", "Warnings only"]].map(([v, l]) => h("button", { class: "lv-" + v.toLowerCase(), "aria-pressed": level === v, onclick: () => { level = v; j.log = []; j.rec = (j.rec || 0) + 1; look(true); emit(); } }, h("i", {}), l)))), j.log.length ? h("ul", { class: "log" }, j.log.map((l) => h("li", { class: l.lvl.toLowerCase() }, h("time", {}, l.at.toLocaleTimeString("en-IE")), h("span", {}, l.m)))) : h("p", { class: "none" }, active(j) || j.runs.length ? "Nothing to show." : "This job has not run yet."));
    return j.runs.length ? h("ul", { class: "runs" }, j.runs.map((r) => h("li", {}, h("b", {}, when(r.at)), h("span", {}, `${num(r.files)} files, ${bytes(r.bytes)} in ${dur(r.secs)}`), h("small", {}, r.failed ? `${r.failed} failed` : r.state === "Completed" ? "No problems" : STATE[r.state])))) : h("p", { class: "none" }, "This job has not finished a run yet.");
  };
  const saveErrors = guard(async (j) => { const r = inApp ? await rpc("jobs.errorsCsv", { id: j.id }) : { filename: `dubdeck-${j.id}-errors.csv`, text: "time,path,reason,tries,message\n" + j.errors.map((e) => [e.at.toISOString(), e.p, e.k, e.n, e.m].map((x) => `"${String(x).replace(/^[=+\-@\t\r]/, "'$&").replace(/"/g, '""')}"`).join(",")).join("\n") }; download(r.filename, r.text); toast("ok", `Saved ${r.filename} in your Downloads folder.`); });
  const schedule = (d, on) => {
    const next = () => { const x = new Date(); x.setHours(2, 0, 0, 0); if (x <= new Date()) x.setDate(x.getDate() + 1); return x; }, s = d.schedule || { start: next().toISOString(), repeat: 1440 }, at0 = new Date(s.start), R = REPEAT.some((x) => x[0] === s.repeat) ? REPEAT : [...REPEAT, [s.repeat, every(s.repeat)]];
    const day = h("input", { type: "date", "aria-label": "Start date", onchange: () => upd() }), t = h("input", { type: "time", "aria-label": "Start time", onchange: () => upd() }), r = h("select", { "aria-label": "Repeat", onchange: () => upd() }, R.map(([v, l]) => h("option", { value: v }, l))), note = h("p", { class: "why" }); day.value = ymd(at0); t.value = clock(at0); r.value = s.repeat;
    const upd = () => { if (!day.value || !t.value) return; const x = new Date(`${day.value}T${t.value}`); let late = false; while (x <= new Date()) { x.setDate(x.getDate() + 1); late = true; } if (late) day.value = ymd(x); d.schedule = mkSched(x, +r.value); paint(); on(); };
    const now = h("button", { type: "button", role: "radio", onclick: () => { d.schedule = null; paint(); on(); } }, "Now"), later = h("button", { type: "button", role: "radio", onclick: upd }, "On a schedule"), row = h("div", { class: "times" }, day, t, r);
    const paint = () => { now.setAttribute("aria-checked", !d.schedule); later.setAttribute("aria-checked", !!d.schedule); row.hidden = !d.schedule; note.textContent = d.schedule ? `Runs ${d.schedule.text}. Press “Set the timer” at step 4 to put it in the list.` : ""; };
    paint(); return h("div", { class: "ctl ctl-seg" }, h("div", { class: "lab" }, h("b", {}, "When to run"), h("p", { class: "why" }, inApp ? "Closing the window is fine: DubDeck waits next to the clock. The PC must be on." : "Closing this page is fine. The PC with DubDeck must be on.")), h("div", { class: "seg", role: "radiogroup" }, now, later), row, note);
  };
  const appSettings = () => {
    const tog = (k, l, w, f) => { const b = h("button", { class: "sw", role: "switch", "aria-label": l, "aria-checked": String(settings[k]), onclick: () => { settings[k] = !settings[k]; b.setAttribute("aria-checked", settings[k]); guard(f)(settings[k]); } }, h("i")); return h("div", { class: "ctl ctl-tog" }, h("div", { class: "lab" }, h("b", {}, l), h("p", { class: "why" }, w)), b); };
    return h("div", { class: "panel" }, tog("autoResumeOnStartup", "Continue after a restart", "Picks up interrupted jobs when DubDeck starts again.", (v) => api.saveSettings({ autoResumeOnStartup: v })), inApp && tog("notify", "Windows notification", "Tells you when a job is done, has problems, or needs you. Not while DubDeck is in front.", (v) => api.saveSettings({ notify: v })), tog("shutdownWhenDone", "Shut down when finished", "Turns the PC off after the last job. Only for this time.", (v) => api.shutdown(v)),
      inApp && !store && h("div", { class: "ctl" }, h("div", { class: "lab" }, h("b", {}, "Administrator rights"), h("p", { class: "why" }, settings.admin ? "On. Open files and owners can be copied. Windows blocks dragging files into this window, and drive letters of a NAS may be missing: type \\\\server\\share instead." : "Off. Needed only to copy files that are open in other programs, and to copy owners.")), !settings.admin && h("button", { class: "act", onclick: guard(async () => { if (!await rpc("app.elevate")) toast("ok", "Nothing changed. Windows did not get a yes."); }) }, "Restart as administrator")),
      settings.dataDir && h("div", { class: "ctl" }, h("div", { class: "lab" }, h("b", {}, "Where jobs and logs are kept"), h("p", { class: "why" }, settings.dataDir))));
  };
  // how many jobs run side by side; part of setting up a copy
  const parallel = () => {
    let wait = 0; const n = h("output", { "aria-live": "polite" }), set = (v) => { settings.maxParallelJobs = Math.max(1, Math.min(16, v)); paint(); clearTimeout(wait); wait = setTimeout(guard(() => api.saveSettings({ maxParallelJobs: settings.maxParallelJobs })), 250); };
    const less = h("button", { type: "button", "aria-label": "Fewer jobs at the same time", onclick: () => set(settings.maxParallelJobs - 1) }, "−"), more = h("button", { type: "button", "aria-label": "More jobs at the same time", onclick: () => set(settings.maxParallelJobs + 1) }, "+");
    const paint = () => { n.textContent = settings.maxParallelJobs; less.disabled = settings.maxParallelJobs <= 1; more.disabled = settings.maxParallelJobs >= 16; };
    paint(); ready.then(paint, () => {}); return h("div", { class: "par", role: "group", "aria-label": "Jobs at the same time" }, h("div", {}, h("b", {}, "Jobs at the same time"), h("small", {}, "Others wait their turn and start by themselves.")), h("div", { class: "step" }, less, n, more));
  };
  // what someone would write on the label: the first two words, and a number right after them ("Street Fighter 6")
  const label = (name) => {
    const w = name.replace(/^(Dry run|Check): /, "").replace(/\.[a-z][a-z0-9]{1,4}$/i, "").split(/[\s._\-–→,()[\]]+/).filter(Boolean).flatMap((x) => (x.length > 13 ? x.replace(/([a-z])([A-Z])/g, "$1 $2").split(" ") : [x]));
    return (w.slice(0, /^\d{1,4}$/.test(w[2] || "") ? 3 : 2).join(" ") || name).slice(0, 26);
  };
  // squeeze a hand-written name that is wider than its label (the width depends on the letters, and on the font having arrived)
  const fitText = (e, max) => { const k = e.textContent + document.fonts.status; if (e.fitted === k) return; e.removeAttribute("textLength"); const w = e.getComputedTextLength(); if (!w) return; e.fitted = k; if (w > max) { e.setAttribute("textLength", max); e.setAttribute("lengthAdjust", "spacingAndGlyphs"); } };
  // the end of the speed scale for one job; the deck and the side monitor share it, so the same speed looks the same
  const RANGES = [240, 600, 1200, 2400, 6000], scale = (j) => RANGES.find((x) => x >= Math.max(...j.hist, j.rate, 1) * 1.02) || 6000;
  // a small cassette for one job: the tape moves from left to right as it copies, and rolls faster when it copies faster
  const tape = () => {
    const S = (t, a, ...k) => { const e = document.createElementNS("http://www.w3.org/2000/svg", t); for (const x in a) e.setAttribute(x, a[x]); e.append(...k); return e; };
    const reel = (x) => { const pack = S("circle", { cx: x, cy: 58, class: "tp-pack" }); return { pack, g: [pack, S("g", { transform: `translate(${x} 58)` }, S("g", { class: "tp-hub" }, S("circle", { r: 11, class: "tp-w" }), ...[0, 60, 120, 180, 240, 300].map((a) => S("rect", { x: -1.6, y: -10, width: 3.2, height: 5, class: "tp-t", transform: `rotate(${a})` })), S("circle", { r: 3, class: "tp-t" })))] }; };
    const L = reel(62), R = reel(138), name = S("text", { x: 100, y: 21, class: "tp-n" }), el = S("svg", { viewBox: "0 0 200 112", class: "tape", "aria-hidden": "true" }, S("rect", { x: 1, y: 1, width: 198, height: 110, rx: 9, class: "tp-shell" }), S("rect", { x: 12, y: 8, width: 176, height: 78, rx: 5, class: "tp-label" }), S("rect", { x: 12, y: 78, width: 176, height: 8, class: "tp-line" }), name, S("rect", { x: 26, y: 29, width: 148, height: 47, rx: 6, class: "tp-win" }), S("svg", { x: 26, y: 29, width: 148, height: 47, viewBox: "26 34.5 148 47" }, ...L.g, ...R.g), S("path", { d: "M46 111l7-17h94l7 17", class: "tp-foot" }));
    return { el, paint: (j) => { const f = Math.min(1, pct(j) / 100), r = (x) => Math.sqrt(190 + x * 680).toFixed(1); L.pack.setAttribute("r", r(1 - f)); R.pack.setAttribute("r", r(f)); const t = label(j.name); if (name.textContent !== t) name.textContent = t; fitText(name, 164); const run = j.state === "Running" ? (j.rate > 100 ? "3" : j.rate > 15 ? "2" : "1") : "0"; if (el.dataset.roll !== run) el.dataset.roll = run; } };
  };
  const host = (m, p) => (inApp ? rpc("window." + m, p) : Promise.resolve());
  const FC = { h, $, mid, label, fitText, RANGES, scale, loose, extras, join, tidy, deletes, files, rpc, past, parallel, tape, host, openHistory: () => {}, bytes, num, dur, leaf, clone, OPT, KINDS, words, GROUPS, inGroup, PRESETS, BUILTIN: Object.keys(USE), preset, changed, savePreset, dropPreset, say, advice, optName, DRIVES, driveOf, nodeAt, measure, howMuch, clash, isRoot, jobs, settings, sys, act, active, create, autoDest, pct, eta, STATE, tone, status, buttons, watch, ctl, browser, record, schedule, appSettings, when, toast, guard, inApp, store, ready, openJob: () => {}, inView: () => false, on: (f) => { subs.add(f); return () => subs.delete(f); }, onData: (f) => dataSubs.add(f) };
  return FC;
})();
