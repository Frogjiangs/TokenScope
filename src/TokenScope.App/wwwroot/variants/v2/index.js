import { renderHeroModels, renderUsageSummary } from "./overview-panels.js";
import { createAnthropicVariantView, createGoogleVariantView } from "./provider-views.js";
import { renderQuotaHistoryChart, renderTokenFlowChart } from "./charts-wiring.js";

export const meta = { id: "v2", label: "宽屏通栏呼吸主力版" };
export const slots = {
  heroModels: renderHeroModels,
  usageSummary: renderUsageSummary,
  quotaHistoryChart: renderQuotaHistoryChart,
  tokenFlowChart: renderTokenFlowChart,
  anthropicView: createAnthropicVariantView,
  googleView: createGoogleVariantView,
};
