// r48 PR-3 — zero-dependency bilingual strings for the multi-harness surfaces.
// Default locale stays zh-CN so existing single-language behaviour is untouched.
// Every entry mirrors REPORT.md §5.3 verbatim; the table lists 21 rows even
// though the brief calls it "20 keys", so all rows are kept and covered by tests.

export const HARNESS_DEFAULT_LOCALE = "zh-CN";

export const HARNESS_LOCALES = Object.freeze(["zh-CN", "en-US"]);

const ZH_CN = Object.freeze({
  "harness.dim.provider": "按供应商",
  "harness.dim.harness": "按工具",
  "harness.section.title": "本机工具拆解",
  "harness.conservation.note": "与全局精确总量严格一致；套壳调用已归至外层工具，绝不双计",
  "harness.tier.10": "T1 原生账本",
  "harness.tier.20": "T2 OTLP 遥测",
  "harness.tier.30": "T3 外壳投影",
  "harness.tier.40": "T4 估算回退",
  "harness.dedup.active": "主计源",
  "harness.dedup.corroborating": "与原生核对（不叠加）",
  "harness.dedup.attributed_via_t1": "原生计账 · 外壳归因",
  "harness.env.windows": "Windows",
  "harness.env.wsl": "WSL · {distro}",
  "harness.env.otlp": "OTLP · 4319",
  "harness.action.add_otlp": "接入更多工具 (OTLP)",
  "harness.action.rescan": "重新发现本机工具",
  "harness.other_bucket": "其他 {count} 个工具",
  "harness.reason.protobuf_json": "请设置 OTEL_EXPORTER_OTLP_PROTOCOL=http/json",
  "harness.reason.wsl_stopped": "WSL 发行版未运行（未自动唤醒）",
  "harness.reason.schema_unsupported": "该工具本地数据库结构已变更，暂不猜测用量",
  "harness.compact.active_strip": "今日工具：{summary}",
});

const EN_US = Object.freeze({
  "harness.dim.provider": "By Provider",
  "harness.dim.harness": "By Harness",
  "harness.section.title": "Detected Harnesses",
  "harness.conservation.note": "Matches verified global total; nested runs are attributed to the outer harness without double-counting",
  "harness.tier.10": "T1 Native Ledger",
  "harness.tier.20": "T2 Verified OTLP",
  "harness.tier.30": "T3 Harness Turn",
  "harness.tier.40": "T4 Fallback Est.",
  "harness.dedup.active": "Primary",
  "harness.dedup.corroborating": "Corroborating Native",
  "harness.dedup.attributed_via_t1": "Native Metered · Outer Attributed",
  "harness.env.windows": "Windows",
  "harness.env.wsl": "WSL · {distro}",
  "harness.env.otlp": "OTLP · 4319",
  "harness.action.add_otlp": "Connect More Harnesses (OTLP)",
  "harness.action.rescan": "Rescan Local Harnesses",
  "harness.other_bucket": "{count} other harnesses",
  "harness.reason.protobuf_json": "Set OTEL_EXPORTER_OTLP_PROTOCOL=http/json",
  "harness.reason.wsl_stopped": "WSL distro stopped (not auto-started)",
  "harness.reason.schema_unsupported": "Local database schema changed; usage not guessed",
  "harness.compact.active_strip": "Today by harness: {summary}",
});

export const HARNESS_I18N = Object.freeze({
  "zh-CN": ZH_CN,
  "en-US": EN_US,
});

export const HARNESS_I18N_KEYS = Object.freeze(Object.keys(ZH_CN));

const hasOwn = (object, key) => Object.prototype.hasOwnProperty.call(object, key);

function pickLocaleHint(preferred) {
  if (typeof preferred === "string") return preferred;
  if (Array.isArray(preferred)) {
    for (const item of preferred) {
      const hint = pickLocaleHint(item);
      if (hint) return hint;
    }
    return "";
  }
  if (preferred && typeof preferred === "object") {
    for (const key of ["uiLanguage", "ui_language", "language", "locale", "lang", "langTag", "languages"]) {
      if (hasOwn(preferred, key)) {
        const hint = pickLocaleHint(preferred[key]);
        if (hint) return hint;
      }
    }
  }
  return "";
}

/** Resolve any caller preference to one of the two supported locales. */
export function resolveHarnessLocale(preferred) {
  const raw = pickLocaleHint(preferred).trim().toLowerCase().replace(/_/g, "-");
  if (!raw) return HARNESS_DEFAULT_LOCALE;
  if (raw === "en" || raw.startsWith("en-")) return "en-US";
  if (raw === "zh" || raw.startsWith("zh-")) return HARNESS_DEFAULT_LOCALE;
  return HARNESS_DEFAULT_LOCALE;
}

/**
 * Translate a harness key and interpolate `{name}` placeholders.
 * Missing params keep their placeholder visible so a broken call is obvious.
 */
export function tHarness(key, params, locale) {
  let values = params;
  let requestedLocale = locale;
  if (typeof params === "string" && locale === undefined) {
    requestedLocale = params;
    values = undefined;
  }
  const resolved = resolveHarnessLocale(requestedLocale);
  const dictionary = HARNESS_I18N[resolved] || ZH_CN;
  const template = hasOwn(dictionary, key)
    ? dictionary[key]
    : hasOwn(ZH_CN, key) ? ZH_CN[key] : undefined;
  if (template === undefined || template === null) return key === undefined || key === null ? "" : String(key);
  if (!values || typeof values !== "object") return template;
  return template.replace(/\{([A-Za-z0-9_]+)\}/g, (match, name) => {
    if (!hasOwn(values, name)) return match;
    const value = values[name];
    return value === undefined || value === null ? match : String(value);
  });
}

function normalizeWslDistro(raw) {
  const value = typeof raw === "string" ? raw.trim() : "";
  return value || "\u2014";
}

/**
 * Format the environment badge for a harness instance:
 * Windows / WSL · <distro> / OTLP · 4319.
 * Accepts either positional arguments or a single instance-like object.
 */
export function formatHarnessEnv(platformEnv, wslDistro, locale) {
  let envValue = platformEnv;
  let distro = wslDistro;
  let requestedLocale = locale;

  if (envValue && typeof envValue === "object") {
    const instance = envValue;
    envValue = instance.platformEnv ?? instance.platform_env ?? instance.env ?? instance.platform;
    distro = instance.wslDistro ?? instance.wsl_distro ?? instance.distro;
    requestedLocale = wslDistro;
  } else if (typeof distro === "string" && locale === undefined && /^(zh|en)([-_]|$)/i.test(distro.trim())) {
    requestedLocale = distro;
    distro = undefined;
  }

  const resolved = resolveHarnessLocale(requestedLocale);
  const rawEnv = envValue === undefined || envValue === null ? "" : String(envValue).trim();
  const lowered = rawEnv.toLowerCase().replace(/[\s-]+/g, "_");

  if (lowered.startsWith("wsl:")) {
    if (distro === undefined || distro === null || String(distro).trim() === "") {
      distro = rawEnv.slice(rawEnv.indexOf(":") + 1);
    }
    return tHarness("harness.env.wsl", { distro: normalizeWslDistro(distro) }, resolved);
  }

  if (lowered === "" || lowered === "windows" || lowered === "win" || lowered === "win32" || lowered === "win64" || lowered === "unknown") {
    return tHarness("harness.env.windows", {}, resolved);
  }
  if (lowered === "wsl" || lowered === "wsl2" || lowered === "linux") {
    return tHarness("harness.env.wsl", { distro: normalizeWslDistro(distro) }, resolved);
  }
  if (lowered === "otlp" || lowered === "otlp_loopback" || lowered === "loopback" || lowered.startsWith("otlp:")) {
    return tHarness("harness.env.otlp", {}, resolved);
  }
  if (lowered === "container" || lowered === "docker") {
    return resolved === "en-US" ? "Container" : "容器";
  }
  if (lowered === "remote" || lowered === "ssh") {
    return resolved === "en-US" ? "Remote" : "远程";
  }
  return rawEnv || "\u2014";
}

const TIER_ALIASES = new Map([
  ["10", 10], ["t1", 10], ["native", 10], ["native_ledger", 10], ["nativeledger", 10],
  ["native_response_ledger", 10], ["nativeresponseledger", 10],
  ["20", 20], ["t2", 20], ["otlp", 20], ["verified_otlp", 20], ["verified_otlp_genai", 20],
  ["verifiedotlp", 20], ["verifiedotlpgenai", 20],
  ["30", 30], ["t3", 30], ["wrapper", 30], ["wrapper_harness_turn", 30],
  ["wrapperharnessturn", 30], ["harness_turn", 30],
  ["40", 40], ["t4", 40], ["fallback", 40], ["fallback_estimate", 40],
  ["fallbackestimate", 40], ["estimate", 40],
]);

/** Normalize a tier value (10/20/30/40, enum name, or key) to 10/20/30/40 or null. */
export function normalizeHarnessTier(tier) {
  let value = tier;
  if (value && typeof value === "object") {
    value = value.sourceTier ?? value.harnessSourceTier ?? value.authorityTier ?? value.tier;
  }
  if (typeof value === "number") {
    return TIER_ALIASES.get(String(value)) ?? null;
  }
  if (typeof value !== "string") return null;
  let text = value.trim();
  if (!text) return null;
  if (text.toLowerCase().startsWith("harness.tier.")) text = text.slice("harness.tier.".length);
  const numeric = Number(text);
  if (Number.isFinite(numeric) && Number.isInteger(numeric)) {
    return TIER_ALIASES.get(String(numeric)) ?? null;
  }
  const lowered = text.toLowerCase();
  if (TIER_ALIASES.has(lowered)) return TIER_ALIASES.get(lowered);
  const compact = lowered.replace(/[^a-z0-9]/g, "");
  return TIER_ALIASES.get(compact) ?? null;
}

/** Format the authority tier badge (T1–T4) in the active locale. */
export function formatHarnessTier(tier, locale) {
  const resolved = normalizeHarnessTier(tier);
  if (resolved === null) return "\u2014";
  return tHarness(`harness.tier.${resolved}`, {}, locale);
}

function normalizeRoleKey(role) {
  let value = role;
  if (value && typeof value === "object") {
    value = value.dedupRole ?? value.dedup_role ?? value.role;
  }
  if (typeof value !== "string") return null;
  const lowered = value.trim().toLowerCase().replace(/[\s-]+/g, "_");
  if (!lowered) return null;
  if (lowered === "primary" || lowered === "active" || lowered === "main" || lowered === "authoritative") {
    return "primary";
  }
  if (lowered === "corroborating" || lowered === "corroborating_native" || lowered === "corroboration_only"
    || lowered === "corroboratingnative" || lowered === "corroborating_native_only") {
    return "corroborating_native";
  }
  if (lowered === "attributed_via_t1" || lowered === "outer_attributed" || lowered === "native_metered_outer_attributed"
    || lowered === "native_metered" || lowered === "wrapper_attributed" || lowered === "attributed") {
    return "outer_attributed";
  }
  if (lowered === "estimated_fallback" || lowered === "estimated" || lowered === "fallback"
    || lowered === "fallback_estimate" || lowered === "t4") {
    return "estimated_fallback";
  }
  return null;
}

/** Canonical dedup role key used by data attributes and status labels. */
export function normalizeHarnessDedupRole(role) {
  return normalizeRoleKey(role) ?? "unknown";
}

/** Format the dedup role label; T4 estimates reuse the T4 badge text. */
export function formatHarnessDedupRole(role, locale) {
  const key = normalizeRoleKey(role);
  if (key === "primary") return tHarness("harness.dedup.active", {}, locale);
  if (key === "corroborating_native") return tHarness("harness.dedup.corroborating", {}, locale);
  if (key === "outer_attributed") return tHarness("harness.dedup.attributed_via_t1", {}, locale);
  if (key === "estimated_fallback") return tHarness("harness.tier.40", {}, locale);
  return "\u2014";
}
