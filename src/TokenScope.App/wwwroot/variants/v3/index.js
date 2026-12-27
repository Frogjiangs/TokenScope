import { renderHeroModels, renderUsageSummary } from "./overview-panels.js";
import { renderQuotaHistoryChart, renderTokenFlowChart } from "./charts-wiring.js";
import { createAnthropicVariantView, createGoogleVariantView } from "./provider-views.js";

export const meta = Object.freeze({
  id: "v3", name: "三厂独立纵柱矩阵版", nameEn: "Executive 3-Provider Pillars",
  lead: "claude-opus-5-5 max", contract: "frontend-fidelity-v2 (A-55)",
  spec: "panel/integration/providers/a55/designs/v3-design-spec.md",
});
export const slots = Object.freeze({
  heroModels: renderHeroModels, usageSummary: renderUsageSummary,
  quotaHistoryChart: renderQuotaHistoryChart, tokenFlowChart: renderTokenFlowChart,
  anthropicView: createAnthropicVariantView, googleView: createGoogleVariantView,
});
