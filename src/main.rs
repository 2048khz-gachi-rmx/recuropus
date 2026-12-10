use clap::Parser;
use regex_lite::{Regex, RegexBuilder};
use std::collections::{HashMap, HashSet};
use std::io::{IsTerminal, Read, Write};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::atomic::{AtomicU32, AtomicU8, Ordering};
use std::sync::mpsc;
use std::sync::{Arc, Mutex, OnceLock};
use std::thread;

const ALBUM_ART_SIZE: u32 = 640; // TODO: this should be a config

// mirrors RecurOpus's Log.cs levels
const DEBUG: u8 = 0;
const INFO: u8 = 1;
const WARN: u8 = 2;
static LEVEL: AtomicU8 = AtomicU8::new(INFO);

fn log(lv: u8, msg: &str) {
    if lv >= LEVEL.load(Ordering::Relaxed) {
        if lv >= WARN {
            eprintln!("{msg}");
        } else {
            println!("{msg}");
        }
    }
}
macro_rules! info { ($($t:tt)*) => { log(INFO, &format!($($t)*)) } }

// --- ANSI colors (gated on stdout being a terminal; NO_COLOR respected) ---
static COLORIZE: OnceLock<bool> = OnceLock::new();

fn colorize() -> bool {
    *COLORIZE.get_or_init(|| {
        #[cfg(windows)]
        enable_vt();
        std::env::var_os("NO_COLOR").is_none() && std::io::stdout().is_terminal()
    })
}

/// conhost needs VT processing enabled before it interprets ANSI; Windows Terminal doesn't care.
#[cfg(windows)]
fn enable_vt() {
    const STD_OUTPUT_HANDLE: i32 = -11;
    const ENABLE_VIRTUAL_TERMINAL_PROCESSING: u32 = 0x0004;
    #[link(name = "kernel32")]
    extern "system" {
        fn GetStdHandle(nStdHandle: i32) -> *mut core::ffi::c_void;
        fn GetConsoleMode(hConsoleHandle: *mut core::ffi::c_void, lpMode: *mut u32) -> i32;
        fn SetConsoleMode(hConsoleHandle: *mut core::ffi::c_void, dwMode: u32) -> i32;
    }
    unsafe {
        let handle = GetStdHandle(STD_OUTPUT_HANDLE);
        if handle.is_null() {
            return;
        }
        let mut mode = 0u32;
        if GetConsoleMode(handle, &mut mode) != 0 {
            SetConsoleMode(handle, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        }
    }
}

fn paint(sgr: &str, text: &str) -> String {
    if colorize() {
        format!("\x1b[{sgr}m{text}\x1b[0m")
    } else {
        text.to_string()
    }
}

// sky  ~ rgb(50,150,250)  -> xterm-256 #5fafff (75)
fn sky(t: &str) -> String { paint("38;5;75", t) }
// orange ~ rgb(250,160,70) -> xterm-256 #ffd787 (222)
fn orange(t: &str) -> String { paint("38;5;222", t) }
fn cyan(t: &str) -> String { paint("36", t) }
fn purple(t: &str) -> String { paint("35", t) }
fn gray(t: &str) -> String { paint("90", t) }
macro_rules! debug { ($($t:tt)*) => { log(DEBUG, &format!($($t)*)) } }
macro_rules! warn_ { ($($t:tt)*) => { log(WARN, &format!($($t)*)) } }
macro_rules! error { ($($t:tt)*) => { log(WARN, &format!($($t)*)) } }

#[derive(Parser, Debug)]
#[command(
    name = "recuropus",
    about = "Recursively convert audio files to Opus format using ffmpeg and opusenc.",
    disable_version_flag = true
)]
struct Args {
    /// Target bitrate in kbps for Opus encoding.
    #[arg(short = 'b', long, default_value_t = 160)]
    bitrate: u32,
    /// Maximum number of simultaneous conversion jobs.
    #[arg(short = 'j', long, default_value_t = default_jobs())]
    maxjobs: usize,
    /// Output directory for converted files.
    #[arg(short = 'o', long = "outdir", alias = "output")]
    outdir: Option<String>,
    /// Input directory to recursively scan for audio files, or a single audio file to convert.
    #[arg(short = 'i', long, default_value = ".")]
    indir: String,
    /// Regex pattern matched against the full file path. Overrides --fileregex and --dirregex if set.
    #[arg(short = 'p', long = "fullregex")]
    fullregex: Option<String>,
    /// Regex pattern to filter filenames.
    #[arg(long = "fileregex")]
    fileregex: Option<String>,
    /// Regex matched against the full directory path.
    #[arg(long = "dirregex")]
    dirregex: Option<String>,
    /// Comma-separated list of audio file extensions to convert.
    #[arg(short = 'e', long, default_value = "wav,mp3,flac,m4a")]
    extensions: String,
    /// Preview actions without performing any conversions or copies.
    #[arg(short = 'd', long)]
    dryrun: bool,
    /// Place all output files directly in the output root, ignoring directory structure.
    #[arg(short = 'f', long)]
    flatten: bool,
    /// Skip copying non-audio files; only convert matching audio files.
    #[arg(short = 'n', long = "nocopy", visible_alias = "convertonly")]
    nocopy: bool,
    /// Enable verbose output.
    #[arg(short = 'v', long)]
    verbose: bool,
    /// Suppress non-error output.
    #[arg(short = 'q', long)]
    quiet: bool,
    /// Make regex pattern matching case-insensitive.
    #[arg(short = 'c', long = "case-insensitive")]
    case_insensitive: bool,
}

fn default_jobs() -> usize {
    thread::available_parallelism().map(|n| n.get()).unwrap_or(1)
}

// clap has no multi-char short flags; translate the C# tool's -fr/-dr/-nc/-ip
fn preprocess(argv: Vec<String>) -> Vec<String> {
    argv.into_iter()
        .map(|a| match a.as_str() {
            "-fr" => "--fileregex".into(),
            "-dr" => "--dirregex".into(),
            "-nc" => "--nocopy".into(),
            "-ip" => "--case-insensitive".into(),
            _ => a,
        })
        .collect()
}

struct Config {
    bitrate: u32,
    maxjobs: usize,
    input: PathBuf,
    full_re: Option<Regex>,
    file_re: Option<Regex>,
    dir_re: Option<Regex>,
    to_convert: HashSet<String>,
    dryrun: bool,
    flatten: bool,
    nocopy: bool,
}

#[derive(Clone)]
struct Job {
    source: PathBuf,
    dest: PathBuf,
}

#[derive(Default)]
struct Walk {
    conversions: Vec<Job>,
    copies: Vec<Job>,
    failures: u32,
}

fn compile_re(pat: &str, ci: bool) -> Result<Regex, String> {
    RegexBuilder::new(pat)
        .case_insensitive(ci)
        .build()
        .map_err(|e| e.to_string())
}

fn abs(p: &Path) -> PathBuf {
    let mut out = std::env::current_dir().unwrap_or_default();
    for c in p.components() {
        match c {
            std::path::Component::ParentDir => {
                out.pop();
            }
            std::path::Component::CurDir => {}
            other => out.push(other),
        }
    }
    out
}

fn trim_end_sep(p: &Path) -> PathBuf {
    let mut s = p.to_string_lossy().into_owned();
    while s.len() > 1 && (s.ends_with('\\') || s.ends_with('/')) {
        s.pop();
    }
    PathBuf::from(s)
}

fn same_path(a: &Path, b: &Path) -> bool {
    let (a, b) = (trim_end_sep(a), trim_end_sep(b));
    if cfg!(windows) {
        a.to_string_lossy().eq_ignore_ascii_case(&b.to_string_lossy())
    } else {
        a == b
    }
}

fn output_file_name(p: &Path) -> String {
    let stem = p.file_stem().and_then(|s| s.to_str()).unwrap_or("");
    const PREFIX: &str = "Topic - ";
    let name = if stem.len() >= PREFIX.len()
        && stem[..PREFIX.len()].eq_ignore_ascii_case(PREFIX)
    {
        &stem[PREFIX.len()..]
    } else {
        stem
    };
    format!("{name}.opus")
}

fn resolve_tool(name: &str) -> String {
    let exe_dir = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(|d| d.to_path_buf()));
    if let Some(dir) = exe_dir {
        let with_ext = if cfg!(windows) { format!("{name}.exe") } else { name.to_string() };
        let bundled = dir.join(with_ext);
        if bundled.is_file() {
            return bundled.to_string_lossy().into_owned();
        }
    }
    name.to_string()
}

fn walk_dir(dir: &Path, ctx: &Ctx, walk: &mut Walk) {
    if !ctx.in_place && same_path(dir, &ctx.output_root) {
        return;
    }
    if let Some(re) = &ctx.config.dir_re {
        if !re.is_match(&dir.to_string_lossy()) {
            debug!("[DIR SKIP] {}", dir.display());
            return;
        }
    }
    let entries = match std::fs::read_dir(dir) {
        Ok(e) => e,
        Err(e) if e.kind() == std::io::ErrorKind::PermissionDenied => {
            warn_!("[NO ACCESS] {}", dir.display());
            return;
        }
        Err(e) => {
            error!("Error thrown while traversing {}\n{e}", dir.display());
            walk.failures += 1;
            return;
        }
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let Ok(ft) = entry.file_type() else { continue };
        if ft.is_symlink() {
            debug!("[SYMLINK SKIP] {}", path.display());
            continue;
        }
        if ft.is_dir() {
            walk_dir(&path, ctx, walk);
            continue;
        }
        handle_file(&path, ctx, walk);
    }
}

fn handle_file(path: &Path, ctx: &Ctx, walk: &mut Walk) {
    let file_name = path.file_name().and_then(|s| s.to_str()).unwrap_or("");
    let ext = path
        .extension()
        .map(|e| format!(".{}", e.to_string_lossy().to_lowercase()))
        .unwrap_or_default();

    if let Some(re) = &ctx.config.file_re {
        if !re.is_match(file_name) {
            debug!("[FILE SKIP] {file_name}");
            return;
        }
    }
    if let Some(re) = &ctx.config.full_re {
        if !re.is_match(&path.to_string_lossy()) {
            debug!("[FULL SKIP] {}", path.display());
            return;
        }
    }

    let dest = if ctx.config.flatten {
        ctx.output_root.join(file_name)
    } else {
        ctx.output_root.join(path.strip_prefix(&ctx.input_root).unwrap_or(path))
    };

    if ctx.config.to_convert.contains(&ext) {
        let dest = dest.with_file_name(output_file_name(path));
        walk.conversions.push(Job { source: path.to_path_buf(), dest });
        return;
    }

    if ctx.config.nocopy || same_path(&dest, path) {
        return;
    }
    walk.copies.push(Job { source: path.to_path_buf(), dest });
}

struct Ctx {
    config: Config,
    input_root: PathBuf,
    output_root: PathBuf,
    in_place: bool,
    ffmpeg_path: String,
    opusenc_path: String,
}

fn rel(root: &Path, p: &Path) -> String {
    p.strip_prefix(root)
        .map(|r| r.to_string_lossy().into_owned())
        .unwrap_or_else(|_| p.to_string_lossy().into_owned())
}

fn run_pool(jobs: Vec<Job>, max: usize, ctx: &Arc<Ctx>, convert: bool) -> u32 {
    let total = jobs.len();
    if total == 0 {
        return 0;
    }

    // Dry run: nothing is written, so the dispatcher just logs each job in
    // queue order and is done with it.
    if ctx.config.dryrun {
        for j in &jobs {
            if convert {
                info!(
                    "[DRY RUN] Encoding {} -> {}",
                    rel(&ctx.input_root, &j.source),
                    rel(&ctx.output_root, &j.dest)
                );
            } else {
                info!("[DRY RUN] Copy {} -> {}", rel(&ctx.input_root, &j.source), j.dest.display());
            }
        }
        return 0;
    }
    let workers = max.clamp(1, total);
    let (tx, rx) = mpsc::channel::<Job>();
    let rx = Arc::new(Mutex::new(rx.into_iter()));
    // free-slot tokens: the dispatcher waits for one before handing out each job,
    // so progress output is paced by job completion instead of by whichever
    // worker thread the OS happened to wake first
    let (slot_tx, slot_rx) = mpsc::channel::<()>();
    for _ in 0..workers {
        let _ = slot_tx.send(());
    }
    let failures = Arc::new(AtomicU32::new(0));

    let threads: Vec<_> = (0..workers)
        .map(|_| {
            let rx = Arc::clone(&rx);
            let failures = Arc::clone(&failures);
            let slot_tx = slot_tx.clone();
            let ctx = Arc::clone(ctx);
            thread::spawn(move || {
                let ctx = ctx.as_ref();
                loop {
                    let Some(job) = rx.lock().unwrap().next() else { break };
                    let ok = if convert {
                        convert_file(&job, ctx)
                    } else {
                        copy_file(&job, ctx)
                    };
                    if !ok {
                        failures.fetch_add(1, Ordering::Relaxed);
                    }
                    let _ = slot_tx.send(());
                }
            })
        })
        .collect();

    let mut index = 0;
    for j in jobs {
        let _ = slot_rx.recv();
        // the dispatcher logs the job and hands it to the queue, so progress
        // output is ordered by construction
        if convert {
            index += 1;
            let rel_source = rel(&ctx.input_root, &j.source);
            info!("{} {}", gray(&format!("[{index}/{total}]")), cyan(&rel_source));
        }
        let _ = tx.send(j);
    }
    drop(tx);
    for t in threads {
        let _ = t.join();
    }
    failures.load(Ordering::Relaxed)
}

fn copy_file(job: &Job, ctx: &Ctx) -> bool {
    let rel_source = rel(&ctx.input_root, &job.source);
    if let Some(parent) = job.dest.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    match std::fs::copy(&job.source, &job.dest) {
        Ok(_) => {
            debug!("[COPY] {rel_source}");
            true
        }
        Err(e) => {
            error!("Job failed: {} -> {}\n{e}", job.source.display(), job.dest.display());
            false
        }
    }
}

fn convert_file(job: &Job, ctx: &Ctx) -> bool {
    let rel_source = rel(&ctx.input_root, &job.source);
    let rel_dest = rel(&ctx.output_root, &job.dest);

    if let Some(parent) = job.dest.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let part = job.dest.with_extension("opus.part");
    let _ = std::fs::remove_file(&part);

    let ffmpeg_args = [
        "-hide_banner",
        "-loglevel", "error",
        "-i", job.source.to_str().unwrap_or_default(),
        "-map_metadata", "0",
        "-metadata", "comment=",
        "-metadata", "purl=",
        "-metadata", "synopsis=",
        "-metadata", "description=",
        "-metadata", "encoder=",
        "-fps_mode", "passthrough",
        "-c:v", "mjpeg",
        "-vf", &format!("scale=-1:'min(iw,{ALBUM_ART_SIZE})'"),
        "-f", "flac",
        "-n",
        "pipe:1",
    ];
    let opusenc_args = [
        "--music",
        "--framesize", "20",
        "--bitrate", &ctx.config.bitrate.to_string(),
        "--quiet",
        "-",
        part.to_str().unwrap_or_default(),
    ];
    debug!("ffmpeg args: {}", ffmpeg_args.join(" "));
    debug!("opusenc args: {}", opusenc_args.join(" "));

    let result = run_pipeline(ctx, &ffmpeg_args, &opusenc_args, &part, &job.dest);
    match result {
        Ok(()) => {
            debug!("OK: {rel_dest}");
            true
        }
        Err(e) => {
            let _ = std::fs::remove_file(&part);
            error!("Conversion failed: {rel_source}: {e}");
            false
        }
    }
}

fn run_pipeline(
    ctx: &Ctx,
    ffmpeg_args: &[&str],
    opusenc_args: &[&str],
    part: &Path,
    dest: &Path,
) -> Result<(), String> {
    let mut ffmpeg = Command::new(&ctx.ffmpeg_path)
        .args(ffmpeg_args)
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|e| e.to_string())?;
    let mut opusenc = match Command::new(&ctx.opusenc_path)
        .args(opusenc_args)
        .stdin(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
    {
        Ok(p) => p,
        Err(e) => {
            // ffmpeg is already running with a piped stdout nobody reads; don't leave it lingering
            let _ = ffmpeg.kill();
            let _ = ffmpeg.wait();
            return Err(e.to_string());
        }
    };

    let ffmpeg_stdout = ffmpeg.stdout.take().unwrap();
    let mut opusenc_stdin = opusenc.stdin.take().unwrap();
    let piper = thread::spawn(move || {
        let mut buf = [0u8; 64 * 1024];
        let mut src = ffmpeg_stdout;
        loop {
            match src.read(&mut buf) {
                Ok(0) | Err(_) => break,
                Ok(n) => {
                    if opusenc_stdin.write_all(&buf[..n]).is_err() {
                        break;
                    }
                }
            }
        }
        let _ = opusenc_stdin.flush();
    });

    let mut ff_err = String::new();
    let mut oe_err = String::new();
    if let Some(mut e) = ffmpeg.stderr.take() {
        e.read_to_string(&mut ff_err).ok();
    }
    if let Some(mut e) = opusenc.stderr.take() {
        e.read_to_string(&mut oe_err).ok();
    }

    let ff_status = ffmpeg.wait();
    piper.join().ok();
    let oe_status = opusenc.wait();

    let combined = [ff_err.trim().to_string(), oe_err.trim().to_string()]
        .into_iter()
        .filter(|s| !s.is_empty())
        .collect::<Vec<_>>()
        .join("\n");

    let ok = matches!(ff_status, Ok(s) if s.success()) && matches!(oe_status, Ok(s) if s.success());
    if ok {
        let _ = std::fs::remove_file(dest);
        std::fs::rename(part, dest).map_err(|e| e.to_string())
    } else {
        Err(if combined.is_empty() { "unknown error".into() } else { combined })
    }
}

fn main() {
    let raw: Vec<String> = std::env::args().collect();
    let args = match Args::try_parse_from(preprocess(raw)) {
        Ok(a) => a,
        Err(e) => {
            eprintln!("{e}");
            std::process::exit(1);
        }
    };

    LEVEL.store(
        if args.verbose { DEBUG } else if args.quiet { WARN } else { INFO },
        Ordering::Relaxed,
    );

    if args.maxjobs < 1 {
        error!("Max jobs must be at least 1, got {}", args.maxjobs);
        std::process::exit(1);
    }

    let input = abs(Path::new(&args.indir));
    let meta = std::fs::metadata(&input);
    let is_file = match &meta {
        Ok(m) if m.is_file() => true,
        Ok(_) => false,
        Err(_) => {
            error!("Input path does not exist: {}", input.display());
            std::process::exit(1);
        }
    };

    let input_root = if is_file {
        trim_end_sep(input.parent().unwrap_or(Path::new(".")))
    } else {
        trim_end_sep(&input)
    };

    let output_root = match &args.outdir {
        Some(o) if !o.is_empty() => {
            let p = Path::new(o);
            if p.is_absolute() { p.to_path_buf() } else { abs(p) }
        }
        _ => {
            if is_file {
                std::env::current_dir().unwrap_or_default()
            } else {
                let name = trim_end_sep(&input_root)
                    .file_name()
                    .and_then(|s| s.to_str())
                    .unwrap_or("out")
                    .to_string();
                abs(Path::new(&name))
            }
        }
    };

    let full_re = args.fullregex.as_deref().map(|p| match compile_re(p, args.case_insensitive) {
        Ok(r) => Some(r),
        Err(e) => {
            error!("Invalid regex pattern\n{e}");
            std::process::exit(1);
        }
    });
    let full_re = full_re.flatten();
    let (file_re, dir_re) = if full_re.is_some() {
        (None, None)
    } else {
        let f = args.fileregex.as_deref().map(|p| match compile_re(p, args.case_insensitive) {
            Ok(r) => Some(r),
            Err(e) => {
                error!("Invalid regex pattern\n{e}");
                std::process::exit(1);
            }
        });
        let d = args.dirregex.as_deref().map(|p| match compile_re(p, args.case_insensitive) {
            Ok(r) => Some(r),
            Err(e) => {
                error!("Invalid regex pattern\n{e}");
                std::process::exit(1);
            }
        });
        (f.flatten(), d.flatten())
    };

    let to_convert: HashSet<String> = args
        .extensions
        .split(',')
        .filter(|s| !s.trim().is_empty())
        .map(|s| {
            let t = s.trim().trim_start_matches('.');
            format!(".{t}")
        })
        .map(|s| s.to_lowercase())
        .collect();

    let config = Config {
        bitrate: args.bitrate,
        maxjobs: args.maxjobs,
        input: input.clone(),
        full_re,
        file_re,
        dir_re,
        to_convert,
        dryrun: args.dryrun,
        flatten: args.flatten,
        nocopy: args.nocopy,
    };

    let ffmpeg_path = resolve_tool("ffmpeg");
    let opusenc_path = resolve_tool("opusenc");

    let in_place = same_path(&input_root, &output_root);
    let ctx = Arc::new(Ctx {
        config,
        input_root: input_root.clone(),
        output_root,
        in_place,
        ffmpeg_path,
        opusenc_path,
    });

    if !ctx.config.dryrun {
        let _ = std::fs::create_dir_all(&ctx.output_root);
    }

    let input_display = if is_file { input.display().to_string() } else { input_root.display().to_string() };
    info!(
        "Converting: {} → {}    @ {}",
        sky(&input_display),
        orange(&ctx.output_root.display().to_string()),
        cyan(&format!("{}kbps ({} concurrent jobs)", ctx.config.bitrate, ctx.config.maxjobs))
    );

    // Phase 1: walk
    let mut walk = Walk::default();
    if is_file {
        queue_single_file(&ctx, &mut walk);
    } else {
        walk_dir(&input_root, &ctx, &mut walk);
    }
    let mut failures = walk.failures;

    // collision check: covers conversions AND copies (flatten can make either collide).
    // Group by case-insensitive dest, but report the original casing.
    let mut by_dest: HashMap<String, (String, Vec<String>)> = HashMap::new();
    for j in walk.conversions.iter().chain(&walk.copies) {
        by_dest
            .entry(j.dest.to_string_lossy().to_lowercase())
            .or_insert_with(|| (j.dest.display().to_string(), Vec::new()))
            .1
            .push(j.source.display().to_string());
    }
    let collisions: Vec<_> = by_dest.iter().filter(|(_, (_, v))| v.len() > 1).collect();
    for (_, (dest, sources)) in &collisions {
        error!("Multiple inputs map to the same output: {dest} <- {}", sources.join(", "));
    }
    if !collisions.is_empty() {
        let exit = failures.saturating_add(collisions.len() as u32).min(255);
        std::process::exit(exit as i32);
    }

    // Phase 2+3 preview line (covers both queues, replacing the old per-phase banners)
    info!(
        "Transcoding {} files; copying {} files as-is",
        purple(&walk.conversions.len().to_string()),
        purple(&walk.copies.len().to_string())
    );

    // Phase 2: copy
    if !walk.copies.is_empty() {
        failures += run_pool(walk.copies, ctx.config.maxjobs, &ctx, false);
    }

    // Phase 3: convert
    if !walk.conversions.is_empty() {
        failures += run_pool(walk.conversions, ctx.config.maxjobs, &ctx, true);
    }

    info!("Done.");
    std::process::exit(failures.min(255) as i32);
}

fn queue_single_file(ctx: &Ctx, walk: &mut Walk) {
    let file_name = ctx.config.input.file_name().and_then(|s| s.to_str()).unwrap_or("");
    let ext = ctx
        .config
        .input
        .extension()
        .map(|e| format!(".{}", e.to_string_lossy().to_lowercase()))
        .unwrap_or_default();

    if let Some(re) = &ctx.config.file_re {
        if !re.is_match(file_name) {
            warn_!("Input file does not match the filename regex: {file_name}");
            walk.failures += 1;
            return;
        }
    }
    if let Some(re) = &ctx.config.full_re {
        if !re.is_match(&ctx.config.input.to_string_lossy()) {
            warn_!("Input file does not match the full path regex: {}", ctx.config.input.display());
            walk.failures += 1;
            return;
        }
    }
    if !ctx.config.to_convert.contains(&ext) {
        warn_!("Input file is not a convertible audio type ({ext}). Add it with -e if intended.");
        walk.failures += 1;
        return;
    }
    let dest = ctx.output_root.join(output_file_name(&ctx.config.input));
    walk.conversions.push(Job { source: ctx.config.input.clone(), dest });
}
