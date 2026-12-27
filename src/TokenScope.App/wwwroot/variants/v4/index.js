import { renderHeroModels, renderUsageSummary } from "./overview-panels.js";
import { createAnthropicVariantView, createGoogleVariantView } from "./provider-views.js";
import { renderQuotaHistoryChart, renderTokenFlowChart } from "./charts-wiring.js";

export const meta = { id: "v4", label: "黄金比例焦点联动版" };
export const slots = {
  heroModels: renderHeroModels,
  usageSummary: renderUsageSummary,
  quotaHistoryChart: renderQuotaHistoryChart,
  tokenFlowChart: renderTokenFlowChart,
  anthropicView: createAnthropicVariantView,
  googleView: createGoogleVariantView,
};
