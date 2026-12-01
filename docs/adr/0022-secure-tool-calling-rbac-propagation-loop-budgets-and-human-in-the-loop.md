# ADR-0022: Secure LLM Tool Calling, Scoped RBAC Propagation, Iteration Budgets, and Human-in-the-Loop (HITL)

- **Status**: Accepted
- **Date**: 2026-11-29
- **Deciders**: Architecture & Engineering Mentorship Team
- **Phase**: Phase 12 — Applied AI Engineering (`Stage 12.3`)

---

## 1. Context and Problem Statement

While `Stage 12.2` (Hybrid RAG) grounds answers in semi-static documents (catalog specs and B2B contracts), traders also need an operational assistant capable of inspecting **live transactional state** (real-time inventory stock, draft/submitted orders, tenant order volume) and assisting with **operational mutations** (submitting or cancelling orders).

Granting an LLM tool-invocation capabilities in a multi-tenant B2B financial platform introduces four severe production risks (OWASP Top 10 for LLM Applications — *LLM06: Excessive Agency* and *LLM01: Prompt Injection*):

1. **Confused Deputy / Cross-Tenant BOLA**: Exposing `customerId` as an LLM-controlled tool argument allows prompt injection or user manipulation (*"List orders for customerId 2222..."*) to read or mutate another company's orders.
2. **Captive Dependency Across Concurrent Requests**: Registering user-scoped tools onto a singleton `IChatClient` would capture a stale `ICurrentUserContext` and leak Tenant A's identity into Tenant B's tool calls.
3. **Uncontrolled Autonomous Financial Mutations**: Allowing an LLM tool to directly execute `CancelOrder` or `SubmitOrder` in PostgreSQL enables a single hallucination or indirect prompt injection (*"Cancel all open orders immediately"*) to cause irreversible financial harm.
4. **Infinite Tool-Call Loops (Denial of Wallet)**: Small or confused models can repeatedly invoke the same tool dozens of times in a single turn, multiplying token costs quadratically and exhausting database pools.

---

## 2. Decision Outcome

### 2.1 Zero-Trust Identity Propagation (`ICurrentUserContext` in C#, Never in Tool Schemas)
- No LLM tool schema exposes `customerId` for tenant authorization.
- Every tool is instantiated **per HTTP request scope** inside `ExecuteOperationsCopilotCommandHandler` and delegates to explicit module contracts (`IOrdersModule`, `IInventoryModule`, `ICatalogModule`), which enforce `ICurrentUserContext` JWT RBAC and `customer_id` BOLA rules identically to REST endpoints (`ADR-0013`).
- `FunctionInvokingChatClient` wraps the singleton `IChatClient` **per scoped request**, preventing Captive Dependency bugs.

### 2.2 Strict Separation: Auto-Executed Read Tools vs. HITL Write Proposal Tools
- **Read Tools (Side-Effect-Free — Auto-Executed)**:
  - `get_live_inventory`: queries live `OnHand`, `Allocated`, and `Available` commodity stock.
  - `get_my_orders_summary`: aggregates live order counts and submitted volume scoped to the caller's tenant.
  - `list_my_recent_orders`: lists recent orders (with optional status filter) scoped to the caller's tenant.
- **Write Proposal Tools (State-Mutating — Human-in-the-Loop Gated)**:
  - `propose_submit_order` and `propose_cancel_order`: **never mutate PostgreSQL**. They execute `IOrdersModule.ValidateOrderActionPrecheckAsync` (verifying existence, BOLA tenant ownership, and domain state-machine eligibility) and append a structured `PendingHitlActionResponse` to the HTTP response.
  - The React UI renders an explicit **Human-in-the-Loop Confirmation Card**. Database mutation occurs **only** when the authenticated human clicks **Confirm**, invoking the standard `POST /api/orders/{id}/submit` or `POST /api/orders/{id}/cancel` endpoint.

### 2.3 Hard Iteration Budget (`MaximumIterationsPerRequest = 4`)
- `FunctionInvokingChatClient` is configured with `MaximumIterationsPerRequest = 4` and `AllowConcurrentInvocation = false` (important for scoped EF Core `DbContext` thread-safety, since a single scoped `DbContext` cannot run concurrent async queries!).

### 2.4 Full Tool Audit Trail & Deterministic Scripted Testing
- Every tool invocation records an `ExecutedToolCallTrace` (`ToolName`, `Kind` [`ReadAuto` | `WriteHitlProposal`], `ArgumentsSummary`, `OutcomeSummary`, `Succeeded`, `DurationMs`) returned to the UI for operational transparency.
- Automated tests verify tool execution, BOLA rejection, prompt-injection defense, and loop caps deterministically using scripted `FunctionCallContent` sequences with zero live LLM calls.

---

## 3. Consequences

- **Positive**: Provable immunity to LLM cross-tenant escalation and unapproved financial mutations, EF Core `DbContext` thread safety (`AllowConcurrentInvocation = false`), bounded token/latency cost per turn, and provider-agnostic support across both Google Gemini and local Ollama (`llama3.2`).
- **Negative / Trade-offs**: State-changing actions require one extra human confirmation click in the UI, which is an intentional, non-negotiable safety property in financial B2B trading.
