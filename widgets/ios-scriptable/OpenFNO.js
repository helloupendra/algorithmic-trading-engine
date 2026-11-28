// Variables used by Scriptable.
// These must be at the very top of the file. Do not edit.
// icon-color: deep-green; icon-glyph: chart-line;

// OpenFNO price widget for iOS, through the free Scriptable app.
// NIFTY 50, BANK NIFTY and SENSEX on the home screen (small, medium) and on
// the Lock Screen (rectangular, inline). Install steps: README.md beside this file.
//
// iOS decides when a widget refreshes, so this is a snapshot with its time on
// it, not a ticker. It never says the market is closed: after hours a grey chip
// names the close on show, and the week replaces the day at weekends.

const API = "https://openfno.com/api/widget/quotes";
const SITE = "https://openfno.com";
const KEY_NAME = "openfno.widget.key";
const CACHE_FILE = "openfno-widget.json";
const SHORT = { NIFTY: "NIFTY", BANKNIFTY: "BANK", SENSEX: "SENSEX" };

// The console's colours (web/src/styles.css), as [light, dark].
const PALETTE = {
  surface: ["#ffffff", "#161a20"], surface2: ["#f4f6f8", "#1c2129"], line: ["#e3e7ec", "#252b34"],
  text: ["#22263a", "#eaeef3"], text2: ["#4a5068", "#aab3c0"], text3: ["#626a80", "#8d98a7"],
  pos: ["#11714c", "#3ccf95"], neg: ["#b73243", "#ff6b7a"], live: ["#086e74", "#3dd6c6"],
  leaf: ["#2fbf8a", "#4fd9a5"], candle: ["#353b52", "#e8ecf1"],
};
// Text and backgrounds follow the phone's theme by themselves.
const dyn = (name) => Color.dynamic(new Color(PALETTE[name][0]), new Color(PALETTE[name][1]));
// A drawn image cannot, so it takes the theme of the moment it is drawn.
const DARK = Device.isUsingDarkAppearance();
const drawn = (name, alpha = 1) => new Color(PALETTE[name][DARK ? 1 : 0], alpha);

// ---------------------------------------------------------------- numbers and times

/** Indian digit grouping: 1,23,456.78 */
function inr(value, decimals = 2) {
  if (typeof value !== "number" || isNaN(value)) return "—";
  const [whole, fraction] = Math.abs(value).toFixed(decimals).split(".");
  const head = whole.slice(0, -3);
  const grouped = (head ? head.replace(/\B(?=(\d{2})+(?!\d))/g, ",") + "," : "") + whole.slice(-3);
  return fraction ? grouped + "." + fraction : grouped;
}

const known = (value) => typeof value === "number" && !isNaN(value);
const sign = (value) => (value > 0 ? "+" : value < 0 ? "−" : "");
const pct = (value) => (known(value) ? sign(value) + Math.abs(value).toFixed(2) + "%" : "—");
const arrowPct = (value, gap = " ") =>
  known(value) ? (value > 0 ? "▲" + gap : value < 0 ? "▼" + gap : "") + Math.abs(value).toFixed(2) + "%" : "—";
const tone = (value) => (value > 0 ? "pos" : value < 0 ? "neg" : "text2");

/** "20:14": India time, whatever the phone's own time zone is. */
function istTime(iso) {
  const at = Date.parse(iso);
  if (isNaN(at)) return "";
  const india = new Date(at + 330 * 60000);
  return String(india.getUTCHours()).padStart(2, "0") + ":" + String(india.getUTCMinutes()).padStart(2, "0");
}

/** What the widgets show, worked out from one response (docs/widget-api.md). */
function view(q) {
  const week = q.state === "weekend" || q.state === "holiday";
  const trading = q.state === "open" || q.state === "preopen";
  const seen = q.indices.map((i) => i.updatedUtc).filter(Boolean).sort().pop() || q.serverUtc;
  const gift = q.state === "evening" && q.gift && known(q.gift.price) ? q.gift : null;
  return {
    week,
    trading,
    preopen: q.state === "preopen",
    holiday: q.state === "holiday",
    chip: trading ? "" : q.chip || "",
    asOf: istTime(seen),
    rows: q.indices.map((i) => ({
      key: i.key,
      name: i.name,
      price: i.price,
      day: i.changePercent,
      // the day's move while there is a day to show, the week's move otherwise
      move: week ? i.weekChangePercent : i.changePercent,
      line: week ? (i.week || []).map((w) => w.close) : i.intraday || [],
      baseline: week ? (i.week && i.week.length ? i.week[0].close : null) : i.previousClose,
    })),
    gift: gift && { price: gift.price, move: gift.changePercent, asOf: istTime(gift.updatedUtc) },
  };
}

// ---------------------------------------------------------------- drawing

/** The OpenFNO mark: a chart candle whose wick grows two leaves. */
function markImage() {
  const ctx = new DrawContext();
  ctx.size = new Size(32, 32);
  ctx.opaque = false;
  ctx.respectScreenScale = true;
  const fill = (colour, build) => {
    const path = new Path();
    build(path);
    ctx.setFillColor(colour);
    ctx.addPath(path);
    ctx.fillPath();
  };
  fill(drawn("leaf"), (p) => {
    p.move(new Point(16, 11.4));
    p.addCurve(new Point(8.4, 4.6), new Point(11.2, 11.4), new Point(8.4, 8.6));
    p.addCurve(new Point(16, 11.4), new Point(12.8, 4.6), new Point(16, 7.2));
    p.closeSubpath();
    p.move(new Point(16, 9.4));
    p.addCurve(new Point(23.6, 2.4), new Point(16, 5.4), new Point(18.8, 2.4));
    p.addCurve(new Point(16, 9.4), new Point(23.6, 6.6), new Point(20.6, 9.4));
    p.closeSubpath();
    p.addRoundedRect(new Rect(14.7, 9, 2.6, 7), 1.3, 1.3);
  });
  fill(drawn("candle"), (p) => {
    p.addRoundedRect(new Rect(10.8, 15, 10.4, 11), 2.3, 2.3);
    p.addRoundedRect(new Rect(14.7, 25, 2.6, 5), 1.3, 1.3);
  });
  return ctx.getImage();
}

/** The small line under each price: the day's five-minute closes, or the week's session closes with a dot on each. */
function sparkImage(values, baseline, colour, dots, width, height) {
  if (!values || values.length < 2) return null;
  const all = known(baseline) ? values.concat([baseline]) : values;
  const low = Math.min(...all);
  const span = Math.max(...all) - low || 1;
  const inset = dots ? 2.5 : 1;
  const x = (i) => inset + ((width - 2 * inset) * i) / (values.length - 1);
  const y = (value) => 2.5 + (height - 5) * (1 - (value - low) / span);

  const ctx = new DrawContext();
  ctx.size = new Size(width, height);
  ctx.opaque = false;
  ctx.respectScreenScale = true;

  if (known(baseline)) {
    ctx.setFillColor(drawn("text3", 0.5));
    for (let dash = 0; dash < width; dash += 5) ctx.fillRect(new Rect(dash, y(baseline) - 0.5, 2, 1));
    const area = new Path();
    area.move(new Point(x(0), y(baseline)));
    values.forEach((value, i) => area.addLine(new Point(x(i), y(value))));
    area.addLine(new Point(x(values.length - 1), y(baseline)));
    area.closeSubpath();
    ctx.setFillColor(drawn(colour, 0.1));
    ctx.addPath(area);
    ctx.fillPath();
  }

  const line = new Path();
  line.move(new Point(x(0), y(values[0])));
  values.forEach((value, i) => i && line.addLine(new Point(x(i), y(value))));
  ctx.setStrokeColor(drawn(colour));
  ctx.setLineWidth(1.5);
  ctx.addPath(line);
  ctx.strokePath();

  if (dots) {
    ctx.setFillColor(drawn(colour));
    values.forEach((value, i) => ctx.fillEllipse(new Rect(x(i) - 1.8, y(value) - 1.8, 3.6, 3.6)));
  }
  return ctx.getImage();
}

// ---------------------------------------------------------------- widget parts

const FONTS = {
  regular: (size) => Font.systemFont(size),
  medium: (size) => Font.mediumSystemFont(size),
  semibold: (size) => Font.semiboldSystemFont(size),
};

function label(stack, text, size, weight, colour) {
  const item = stack.addText(text);
  item.font = FONTS[weight](size);
  if (colour) item.textColor = dyn(colour);
  item.lineLimit = 1;
  return item;
}

function picture(stack, image, width, height) {
  const item = stack.addImage(image);
  item.imageSize = new Size(width, height);
  return item;
}

/** The quiet grey chip that names the close on show. */
function chip(stack, text) {
  const pill = stack.addStack();
  pill.backgroundColor = dyn("surface2");
  pill.borderColor = dyn("line");
  pill.borderWidth = 1;
  pill.cornerRadius = 8;
  pill.setPadding(2, 7, 2, 7);
  const item = pill.addText(text);
  item.font = Font.semiboldSystemFont(9.5);
  item.textColor = dyn("text2");
  item.lineLimit = 1;
}

function rule(widget) {
  const line = widget.addStack();
  line.backgroundColor = dyn("line");
  line.size = new Size(0, 1);
  line.addSpacer();
}

function header(widget, title) {
  const head = widget.addStack();
  head.centerAlignContent();
  head.spacing = 5;
  picture(head, markImage(), 15, 15);
  label(head, title, 11.5, "semibold", "text");
  head.addSpacer();
  return head;
}

// ---------------------------------------------------------------- the four widgets

/** Home screen, small: one index large, the others one line each. */
function small(widget, v, pick) {
  widget.setPadding(13, 14, 12, 14);
  const main = v.rows.find((row) => row.key === pick) || v.rows[0];
  const head = header(widget, main.name);
  if (v.trading) label(head, v.asOf, 10, "regular", "text3");
  // a holiday's name rarely fits here, so the chip says Holiday
  else if (v.chip) chip(head, v.chip.length <= 10 ? v.chip : v.holiday ? "Holiday" : v.chip.slice(0, 10));

  widget.addSpacer(6);
  label(widget, inr(main.price), 22, "semibold", "text").minimumScaleFactor = 0.7;
  const change = widget.addStack();
  change.spacing = 4;
  if (v.week) label(change, "This week", 11, "medium", "text3");
  label(change, arrowPct(main.move), v.week ? 11 : 12, "semibold", tone(main.move));

  widget.addSpacer();
  rule(widget);
  widget.addSpacer(5);
  const mini = (name, value, move, colour) => {
    const line = widget.addStack();
    label(line, name, 10.5, "regular", colour);
    line.addSpacer();
    label(line, value, 10.5, "semibold", tone(move));
  };
  v.rows.filter((row) => row !== main).forEach((row) => mini(row.name, pct(row.move), row.move, "text2"));
  if (v.gift) mini("GIFT · " + v.gift.asOf, pct(v.gift.move), v.gift.move, "live");
}

/** Home screen, medium: the three indices side by side; GIFT Nifty in the evening. */
function medium(widget, v) {
  widget.setPadding(13, 15, 13, 15);
  const head = header(widget, "OpenFNO");
  if (v.trading) label(head, (v.preopen ? "Pre-open" : "NSE open") + " · as of " + v.asOf + " IST", 10, "regular", "text3");
  else if (v.chip) chip(head, v.chip);

  widget.addSpacer();
  const columns = widget.addStack();
  columns.topAlignContent();
  v.rows.forEach((row, i) => {
    if (i) columns.addSpacer();
    const column = columns.addStack();
    column.layoutVertically();
    column.spacing = 1;
    label(column, row.name, 10, "medium", "text3");
    label(column, inr(row.price), 15, "semibold", "text").minimumScaleFactor = 0.8;
    if (v.week) {
      const line = column.addStack();
      line.spacing = 3;
      label(line, "Week", 11, "regular", "text3");
      label(line, arrowPct(row.move), 11, "semibold", tone(row.move));
    } else {
      label(column, pct(row.move), 11.5, "semibold", tone(row.move));
    }
    // in the evening the space under the prices goes to GIFT Nifty instead
    const image = v.gift ? null : sparkImage(row.line, row.baseline, tone(row.move), v.week, 84, 24);
    if (image) {
      column.addSpacer(5);
      picture(column, image, 84, 24);
    }
  });

  if (v.gift) {
    widget.addSpacer(9);
    rule(widget);
    widget.addSpacer(8);
    const line = widget.addStack();
    line.centerAlignContent();
    line.spacing = 7;
    label(line, "GIFT Nifty", 11.5, "semibold", "live");
    label(line, inr(v.gift.price), 13, "semibold", "text");
    label(line, pct(v.gift.move), 11.5, "semibold", tone(v.gift.move));
    line.addSpacer();
    label(line, "as of " + v.gift.asOf + " IST", 10, "regular", "text3");
  }
}

/** Lock Screen, rectangular. iOS draws it in one colour, so arrows carry the direction. */
function rectangular(widget, v) {
  v.rows.forEach((row) => {
    const line = widget.addStack();
    line.centerAlignContent();
    line.spacing = 6;
    label(line, SHORT[row.key] || row.key, 10.5, "semibold").textOpacity = 0.7;
    label(line, inr(row.price, 0), 13, "semibold");
    line.addSpacer();
    label(line, arrowPct(row.day, ""), 11, "medium");
  });
}

/** Lock Screen, the single line above the clock. */
function inline(widget, v, pick) {
  const row = v.rows.find((r) => r.key === pick) || v.rows[0];
  widget.addText((SHORT[row.key] || row.key) + " " + inr(row.price, 0) + " " + arrowPct(row.day, ""));
}

function build(family, quotes, problem, pick) {
  const widget = new ListWidget();
  widget.url = SITE;
  const lockScreen = family === "accessoryRectangular" || family === "accessoryInline";
  if (!lockScreen) widget.backgroundColor = dyn("surface");
  const trading = quotes && (quotes.state === "open" || quotes.state === "preopen");
  widget.refreshAfterDate = new Date(Date.now() + (trading ? 5 : 30) * 60000);

  if (!quotes || !Array.isArray(quotes.indices) || !quotes.indices.length) {
    const note = label(widget, problem || "No prices yet", lockScreen ? 12 : 12.5, "medium", lockScreen ? null : "text2");
    note.lineLimit = 3;
    return widget;
  }
  const v = view(quotes);
  if (family === "accessoryInline") inline(widget, v, pick);
  else if (family === "accessoryRectangular") rectangular(widget, v);
  else if (family === "small") small(widget, v, pick);
  else medium(widget, v);
  return widget;
}

// ---------------------------------------------------------------- the key, the request, the cache

async function askForKey() {
  const alert = new Alert();
  alert.title = "OpenFNO widget key";
  alert.message = "Paste the key for this phone. It is kept in the iOS Keychain and sent only to openfno.com.";
  alert.addSecureTextField("Widget key", "");
  alert.addAction("Save");
  alert.addCancelAction("Cancel");
  if ((await alert.presentAlert()) !== 0) return null;
  const key = (alert.textFieldValue(0) || "").trim();
  if (!key) return null;
  Keychain.set(KEY_NAME, key);
  return key;
}

function cachePath() {
  const files = FileManager.local();
  return files.joinPath(files.cacheDirectory(), CACHE_FILE);
}

function readCache() {
  try {
    const files = FileManager.local();
    return files.fileExists(cachePath()) ? JSON.parse(files.readString(cachePath())) : null;
  } catch (error) {
    return null;
  }
}

/** Returns { quotes, problem }. On any failure it falls back to the last good answer. */
async function fetchQuotes(key) {
  try {
    const request = new Request(API);
    request.headers = { "X-Widget-Key": key };
    request.timeoutInterval = 10;
    const text = await request.loadString();
    const status = request.response ? request.response.statusCode : 200;
    if (status === 401 || status === 403) return { quotes: null, problem: "Widget key not accepted. Open the script in Scriptable to change it." };
    if (status >= 300) throw new Error("status " + status);
    const quotes = JSON.parse(text);
    if (!quotes || !Array.isArray(quotes.indices)) throw new Error("not a quotes answer");
    FileManager.local().writeString(cachePath(), text);
    return { quotes, problem: null };
  } catch (error) {
    return { quotes: readCache(), problem: "Cannot reach OpenFNO" };
  }
}

// ---------------------------------------------------------------- run

async function main() {
  let key = Keychain.contains(KEY_NAME) ? Keychain.get(KEY_NAME) : null;
  let family = config.widgetFamily;

  if (config.runsInApp) {
    // Run from inside Scriptable: add or change the key, or look at a widget.
    const menu = new Alert();
    menu.title = "OpenFNO widget";
    menu.message = key ? "The widget key is saved." : "Add your widget key first.";
    const choices = [key ? "Change widget key" : "Add widget key", "Preview medium", "Preview small", "Preview Lock Screen"];
    choices.forEach((choice) => menu.addAction(choice));
    menu.addCancelAction("Close");
    const chosen = await menu.presentSheet();
    if (chosen < 0) return;
    if (chosen === 0) {
      key = (await askForKey()) || key;
      family = "medium";
    } else {
      family = ["medium", "small", "accessoryRectangular"][chosen - 1];
    }
  }

  const pick = (args.widgetParameter || "").trim().toUpperCase().replace(/\s+/g, "");
  const answer = key
    ? await fetchQuotes(key)
    : { quotes: null, problem: "Open OpenFNO in the Scriptable app once to add your widget key." };
  const widget = build(family || "medium", answer.quotes, answer.problem, pick);

  if (config.runsInApp) {
    if (family === "small") await widget.presentSmall();
    else if (family === "accessoryRectangular") await widget.presentAccessoryRectangular();
    else await widget.presentMedium();
  } else {
    Script.setWidget(widget);
  }
}

await main();
Script.complete();
