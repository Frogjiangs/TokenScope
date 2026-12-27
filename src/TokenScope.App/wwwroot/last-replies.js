// What a page showed last, for the next time it is opened. While it is in use everything stays in memory. It is
// written once, when the window is hidden or closed, and read once, when a page starts.
const prefix = "tokenscope-last-reply-v1:";
const mark = "~";
const plain = value => value !== null && typeof value === "object" && !Array.isArray(value);

// A chart has thousands of rows of one shape. They are written by column: a value that repeats once with its count,
// a time by what differs from the one before. Nothing is rounded or left out.
function column(values) {
  const runs = [];
  for (const value of values) {
    if (runs.length && runs.at(-2) === value) runs[runs.length - 1]++;
    else runs.push(value, 1);
  }
  if (runs.length <= values.length) return { runs };
  if (!values.every(value => typeof value === "string" && !value.includes("|"))) return { values };
  const [first] = values;
  let end = first.length;
  for (const value of values) {
    let same = 0;
    while (same < end && value.at(-1 - same) === first.at(-1 - same)) same++;
    end = same;
  }
  let before = "";
  return { end: first.slice(first.length - end), parts: values.map(value => {
    const text = value.slice(0, value.length - end);
    let same = 0;
    while (same < 35 && same < text.length && text[same] === before[same]) same++;
    before = text;
    return same.toString(36) + text.slice(same);
  }).join("|") };
}

function cells({ runs, values, end, parts }) {
  if (runs) return runs.flatMap((value, i) => i % 2 ? [] : Array(runs[i + 1]).fill(value));
  if (values) return values;
  let before = "";
  return parts.split("|").map(part => (before = before.slice(0, parseInt(part[0], 36)) + part.slice(1)) + end);
}

function pack(value) {
  if (Array.isArray(value)) {
    const fields = value.length >= 12 && plain(value[0]) ? Object.keys(value[0]) : [];
    return fields.length && value.every(row => plain(row) && Object.keys(row).length === fields.length
      && fields.every(name => Object.hasOwn(row, name) && (row[name] === null || typeof row[name] !== "object")))
      ? { [mark]: fields, rows: value.length, columns: fields.map(name => column(value.map(row => row[name]))) }
      : value.map(pack);
  }
  if (!plain(value)) return value;
  if (Object.hasOwn(value, mark)) throw new TypeError("Reserved field name");
  return Object.fromEntries(Object.entries(value).map(([name, item]) => [name, pack(item)]));
}

export function unpack(value) {
  if (Array.isArray(value)) return value.map(unpack);
  if (!plain(value)) return value;
  const fields = value[mark];
  if (!fields) return Object.fromEntries(Object.entries(value).map(([name, item]) => [name, unpack(item)]));
  const columns = value.columns.map(cells);
  if (columns.some(list => list.length !== value.rows)) throw new TypeError("Damaged rows");
  return Array.from({ length: value.rows }, (_, i) => Object.fromEntries(fields.map((name, n) => [name, columns[n][i]])));
}

// JSON of the same content, usually a fifth as long for a chart. Browsers store a text with one Chinese character
// in it at twice the size, so such characters are written by number.
export const compact = value => JSON.stringify(pack(value))
  .replace(/[\u0100-\uffff]/g, char => "\\u" + char.charCodeAt(0).toString(16).padStart(4, "0"));

const same = (a, b) => Boolean(a && b) && a.bootId === b.bootId && a.scopeEpoch === b.scopeEpoch;

// Answers of routes that can take many seconds. `owner` names the run of the service and the account scope that they
// belong to. `take` never gives out the answers of any other; `last` does, and says so. The page may be open in two
// tabs: whichever is left last, the later answer stays.
export function createShelf({ storage = null, owner, limit = 256 * 1024 } = {}) {
  const held = new Map();
  // What was shown last, also before the service was started anew or a login changed. Whoever draws it says from when
  // it is and that its account is being confirmed, until the same part has been read anew.
  const last = name => {
    try {
      const kept = held.get(name) ?? unpack(JSON.parse(storage?.getItem(prefix + name) ?? null));
      return kept ? { data: kept.data, at: kept.at, current: same(kept, owner()) } : null;
    } catch { return null; }
  };
  return {
    last,
    put(name, data) {
      const { bootId, scopeEpoch } = owner() ?? {};
      if (storage && bootId) held.set(name, { at: Date.now(), bootId, scopeEpoch, data });
    },
    take(name) {
      const kept = last(name);
      return kept?.current ? kept.data : null;
    },
    save() {
      for (const [name, kept] of held) {
        held.delete(name);
        try {
          if (/^\{"at":(\d+)/.exec(storage.getItem(prefix + name))?.[1] > kept.at) continue;
          const text = compact(kept);
          if (text.length <= limit) storage.setItem(prefix + name, text);
        } catch { /* storage is optional */ }
      }
    },
  };
}
