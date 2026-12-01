# ADR-0023: Deterministic Workflows vs. Autonomous Agents & Read-Only TradeFlow MCP Server

- **Status**: Accepted
- **Date**: 2026-11-30
- **Deciders**: Architecture & Engineering Mentorship Team
- **Phase**: Phase 12 — Applied AI Engineering (`Stage 12.4`)

---

## 1. Context and Problem Statement

After building single-turn structured extraction (`Stage 12.1`), Hybrid RAG (`Stage 12.2`), and open tool-calling loops (`Stage 12.3`), TradeFlow requires two additional production AI capabilities:

1. **Pre-Submission Trade Risk & Order Readiness Advisor**: Traders need a consolidated risk assessment for any Draft order (checking live warehouse stock for every line, corporate credit limit, contract terms, and minimum order value). Implementing this via an open-ended autonomous agent loop would waste tokens across multiple round-trips and risk skipping mandatory checks.
2. **External Agent & IDE Interoperability (Model Context Protocol — MCP)**: External AI clients (IDEs, desktop assistants, enterprise orchestrators) need a standardized way to inspect TradeFlow's catalog, stock liquidity, and architecture without bespoke per-client plugins.

---

## 2. Decision Outcome

### 2.1 Deterministic Workflow + Authoritative Evaluator (`AssessOrderRiskCommand`)
- **Rule of 80/20**: Whenever the required verification steps are known at design time, C# orchestrates a **Deterministic Workflow** instead of an autonomous agent loop:
  1. Fetch tenant-verified order details (`IOrdersModule`, enforcing `ADR-0013` BOLA).
  2. Execute deterministic **Inventory Stock Check** (`IInventoryModule`) and **Customer Credit & Contract Check** (`ICustomersModule`).
  3. Compute the authoritative `RiskVerdict` (`Ready`, `Caution`, `Blocked`) in deterministic C# rules **before** invoking the LLM.
  4. Execute **one single** `IChatClient.GetResponseAsync` call with `ChatResponseFormat.ForJsonSchema` to synthesize an executive brief and recommended actions.
- **Safety Invariant**: Even if the LLM produces an overly optimistic prose summary, the deterministic C# `RiskVerdict` (`Blocked` on insufficient stock or credit limit breach) cannot be overridden by model output.

### 2.2 Dedicated `.NET` TradeFlow MCP Server (`TradeFlow.McpServer`)
- Implemented as a separate console host (`src/TradeFlow.McpServer`) speaking **JSON-RPC 2.0 over `stdio`** (`initialize`, `notifications/initialized`, `tools/list`, `tools/call`, `resources/list`, `resources/read`).
- **Strict `stdout` Hygiene**: All diagnostics and ASP.NET/EF logs are routed exclusively to **`stderr`** so `stdout` remains 100% pure for newline-delimited JSON-RPC frames.
- **Read-Only Initial Surface**: Exposes only non-mutating operational tools (`list_catalog_products`, `get_live_inventory`) and resources (`tradeflow://catalog/products`, `tradeflow://architecture/overview`), deferring authenticated write operations to OAuth-protected remote HTTP/SSE MCP transports.

---

## 3. Consequences

- **Positive**: Predictable 1-call LLM latency and token cost for risk assessments, mathematically guaranteed risk verdicts, standard MCP interoperability across AI clients, and fast in-memory `TextReader`/`TextWriter` protocol tests for the MCP server.
- **Negative / Trade-offs**: Because all `IModuleDbContext` instances within a single DI scope share one `NpgsqlConnection` (`ADR-0010`), deterministic DB checks inside one scoped request execute sequentially rather than via `Task.WhenAll` on the same connection, avoiding `NpgsqlOperationInProgressException` while still completing in single-digit milliseconds.
