import { apiFetch, apiStreamPost } from '../../shared/api/httpClient';

export interface VerifiedDraftLineItemDto {
  productId: string;
  sku: string;
  productName: string;
  category: string;
  unitOfMeasure: string;
  authoritativeUnitPrice: number;
  catalogCurrency: string;
  quantity: number;
  minimumOrderQuantity: number;
  estimatedLineTotal: number;
  matchNote?: string | null;
}

export interface AiTokenUsageSummaryDto {
  provider: string;
  modelId: string;
  inputTokens: number;
  outputTokens: number;
  totalTokens: number;
  latencyMs: number;
}

export interface OrderDraftProposalDto {
  recommendedCurrency: string;
  recommendedMinimumOrderValue?: number | null;
  estimatedTotalAmount: number;
  verifiedItems: VerifiedDraftLineItemDto[];
  unmatchedRequests: string[];
  validationWarnings: string[];
  assistantSummary: string;
  telemetry: AiTokenUsageSummaryDto;
}

export interface SseTokenEvent {
  type: 'delta' | 'done' | 'error';
  text: string;
  code?: string | null;
}

export interface KnowledgeCitationDto {
  sourceType: string;
  sourceId: string;
  title: string;
  snippet: string;
  isTenantConfidential: boolean;
  customerId?: string | null;
  cosineSimilarity: number;
  rrfScore: number;
  matchedVector: boolean;
  matchedLexical: boolean;
  citedByModel: boolean;
}

export interface KnowledgeAnswerDto {
  answer: string;
  hasSufficientEvidence: boolean;
  embeddingModel: string;
  autoIndexedOnDemand: boolean;
  citations: KnowledgeCitationDto[];
  telemetry: AiTokenUsageSummaryDto;
}

export interface KnowledgeReindexDto {
  embeddingModel: string;
  catalogProductsIndexed: number;
  customerContractsIndexed: number;
  totalChunksStored: number;
  elapsedMs: number;
}

export async function askKnowledgeQuestion(question: string, topK = 5): Promise<KnowledgeAnswerDto> {
  return apiFetch<KnowledgeAnswerDto>('/api/ai/knowledge/ask', {
    method: 'POST',
    body: JSON.stringify({ question, topK })
  });
}

export async function reindexKnowledgeBase(): Promise<KnowledgeReindexDto> {
  return apiFetch<KnowledgeReindexDto>('/api/ai/knowledge/reindex', {
    method: 'POST',
    body: JSON.stringify({})
  });
}

export interface ExecutedToolCallTraceDto {
  toolName: string;
  kind: 'ReadAuto' | 'WriteHitlProposal' | string;
  argumentsSummary: string;
  outcomeSummary: string;
  succeeded: boolean;
  durationMs: number;
}

export interface PendingHitlActionDto {
  proposalId: string;
  actionType: 'SubmitOrder' | 'CancelOrder' | string;
  orderId: string;
  currentStatus: string;
  currency: string;
  totalAmount: number;
  lineCount: number;
  cancellationReason?: string | null;
  confirmationPrompt: string;
}

export interface OperationsCopilotDto {
  assistantReply: string;
  executedTools: ExecutedToolCallTraceDto[];
  pendingConfirmations: PendingHitlActionDto[];
  telemetry: AiTokenUsageSummaryDto;
}

export async function executeOperationsChat(message: string): Promise<OperationsCopilotDto> {
  return apiFetch<OperationsCopilotDto>('/api/ai/operations/chat', {
    method: 'POST',
    body: JSON.stringify({ message })
  });
}

export interface RiskCheckItemDto {
  stage: string;
  status: 'Passed' | 'Caution' | 'Blocked' | string;
  detail: string;
  durationMs: number;
}

export interface OrderRiskAssessmentDto {
  orderId: string;
  orderStatus: string;
  verdict: 'Ready' | 'Caution' | 'Blocked' | string;
  orderTotalAmount: number;
  currency: string;
  companyName?: string | null;
  customerCreditLimit?: number | null;
  deterministicChecks: RiskCheckItemDto[];
  executiveBrief: string;
  recommendedActions: string[];
  telemetry: AiTokenUsageSummaryDto;
}

export async function assessOrderRisk(orderId: string): Promise<OrderRiskAssessmentDto> {
  return apiFetch<OrderRiskAssessmentDto>(`/api/ai/orders/${orderId}/assess-risk`, {
    method: 'POST',
    body: JSON.stringify({})
  });
}

export async function parseOrderDraftWithAi(prompt: string): Promise<OrderDraftProposalDto> {
  return apiFetch<OrderDraftProposalDto>('/api/ai/orders/parse-draft', {
    method: 'POST',
    body: JSON.stringify({ prompt })
  });
}

export async function streamTradeBriefing(
  question: string,
  onEvent: (evt: SseTokenEvent) => void,
  signal?: AbortSignal
): Promise<void> {
  await apiStreamPost(
    '/api/ai/orders/stream-briefing',
    { question },
    (rawJson) => {
      const parsed = JSON.parse(rawJson) as SseTokenEvent;
      onEvent(parsed);
    },
    signal
  );
}
