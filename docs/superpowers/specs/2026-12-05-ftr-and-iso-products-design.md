# FTRs and North American ISO/RTO Products — Phased Architecture and Delivery Design

Date: 2026-12-05

Status: **Proposed architectural design (pending owner review and approval before implementation).** Decision records (`D536+`) and SQL migrations (`0488+`) will be assigned slice by slice on implementation. This document records agreed design choices and proposed contracts; it is not evidence of implemented or qualified capability.

## 1. Purpose, Scope, and Relationship to Existing Foundations

OpenETRM already provides core power-market building blocks: DST-safe native half-open UTC interval grids with `iana` and `fixed_offset` clocks (`PowerClock`, `PowerHours`), weekday/holiday `TimeOfUse` bitmaps, bounded PJM/ERCOT captured price feeds (`PowerPriceClient`, `PowerImportProtocol`, `power_data`), forward-to-actual interval pricing (`IntervalPriceResolver`), physical and virtual PPAs (`PpaInstrument`), thermal/battery/solar operating rights (`OperatingFacilities`), deterministic high-precision normal distribution primitives (`NormalDistribution` on `LatticeDecimal`), hosted-safe retained-file intake (`ExchangeIntake`, D527/D529/D532), mandatory `Instrument`/`Side` composition (D417), and unit/Side economic equivalence and cross-book reuse (D516).

As recorded in [power-curve-composition.md](../../power-curve-composition.md#iso-product-boundary), [front-to-back-coverage.md](../../front-to-back-coverage.md), and [iso-settlement-charges.md](../../iso-settlement-charges.md), organized ISO/RTO trading products remain outside implemented power scope today. This specification defines an end-to-end, seven-slice architecture covering all seven North American ISO/RTO product families across all seven major North American ISOs (**PJM, ERCOT, MISO, CAISO, NYISO, ISO-NE, SPP**), anchored first by executable **PJM** and **ERCOT** acceptance suites:

1. **ISO Market Topology, Versioned Pnode Registry, and Multi-Component LMPs / Auction Clearing Prices** (Slice 1)
2. **FTRs / CRRs / TCRs / TCCs — Obligations** (Slice 2)
3. **FTR / CRR Options, Auction Revenue Rights (ARRs), Bid Staging, and ISO Credit Assessment** (Slice 3)
4. **Virtuals and Convergence Bids (INCs, DECs, PJM Up-to-Congestion, ERCOT DAM PTP)** (Slice 4)
5. **ISO Settlement Statements, Charge-Code Reconciliation, Resettlements, and Disputes** (Slice 5, realizing [iso-settlement-charges.md](../../iso-settlement-charges.md))
6. **ISO Capacity (RPM / ICAP / FCM / PRA / RA) and Ancillary Services** (Slice 6)
7. **DA/RT Physical Energy Schedules, Internal Bilateral Transactions (IBTs), and Real-Time Imbalance** (Slice 7)

### Non-Negotiable Architectural Principles

Every slice upholds OpenETRM's existing domain contracts without exception:

- **No universal ISO switch and no silent defaults:** Market clock, LMP decomposition formula, congestion sign convention, interval cadence, rights eligibility, auction billing schedule, valuation policy, option volatility/correlation source, funding-ratio assumption, and settlement finality belong to explicit, versioned market or contract records. Missing, ambiguous, or market-disallowed settings refuse with structured errors.
- **Mandatory `Instrument`/`Side` composition (D417) and unit/Side reuse (D516):** Every ISO financial product derives from `SidedInstrument` and composes concrete `Side` subclasses marked with `[EconomicDefinition]` and `[IdentityField]`, deduplicated atomically on booking with separate per-trade `binding_id`s and validated via `InstrumentIdentityMap.Retain`.
- **Black-box valuation and generic scenario risk:** `Instrument` and `Side` instances resolve declared market inputs from the supplied scenario context. Risk applies generic market shocks to immutable scenario layers, invokes standard PV contracts, and buckets resulting PV differences by shocked factor/tenor—never assigning exposure outside repricing or adding ISO-specific shock hacks.
- **Strict dependency honesty:** An all-in or path-spread mark carries no inferred nodal exposure; nodal curves carry explicit node dependencies; option spread volatility never silently infers correlation.
- **Bi-temporal, idempotent, RLS-enforced persistence:** Unmodified PostgreSQL (`track_commit_timestamp=on`), commit-certified D375 `known_at` receipts, D238 first-outcome `request_id` idempotency, immutable fact tables (`market_data.guard_knowledge_receipt()`), `ENABLE`/`FORCE ROW LEVEL SECURITY`, and `SECURITY DEFINER` `security.*` functions owned by `openetrm_security_owner`.
- **Presentation-only TypeScript UI:** All pricing, schedules, TOU filtering, Bachelier math, funding proration, settlement reconciliation, and totals execute in the managed backend. All user-facing UI elements use shared filterable tables (`data-grid.ts`, `regular-table.ts`), plain domain labels (`display-labels.ts`), user-zone timestamp rendering (`user-time-display.ts`, `zonedInput`/`zonedField`), date-only contractual operating/payment days (`UtcPaymentDay`), and collapsible "Audit & technical details" disclosures for UUIDs and hashes.

---

## 2. Explicit 7-ISO Market Contract Matrix

ISO rules differ in economically decisive ways (notably MISO's non-DST fixed EST clock, NYISO's inverted congestion sign convention, ERCOT's SPP-based CRR settlement and 15-minute RT cadence, CAISO's WECC 6x16 peak definition, and obligation-only rules in NYISO/ISO-NE/SPP). Each ISO is therefore represented as an explicit, versioned market contract rather than a shared template with overrides.

| ISO/RTO | Market Clock (`ref_data.clock_rules`) | Currency | DA / RT Energy Cadence | LMP Formula & Congestion Payoff Sign | Congestion Right Name & Settlement Basis | Standard Rights TOU Classes | Obligation / Option Support | Auction Cost Billing Style | Virtual / Convergence Products | Capacity Market Contract | Key Ancillary Services |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| **PJM** | `iana`: `America/New_York` (EPT, DST) | USD | DA: 60 min; RT: 60 min | `LMP = Energy + Congestion + Loss` (`+1`) | **FTR** — DA `congestion_component`: `+(Sink - Source)` | `24H`, `OnPeak` (5x16 HE 08–23 ex-NERC), `OffPeak` | Obligation & Option | Pro-rata monthly/daily installments over delivery period | `INC`, `DEC`, `UTC` (Up-to-Congestion; explicit versioned marginal-loss rule) | **RPM** (BRA & Incremental Auctions, UCAP MW-day, Jun–May delivery year) | Regulation (`RegA`/`RegD`), Synchronized, Primary/Non-Sync, Secondary Reserve |
| **ERCOT** | `iana`: `America/Chicago` (CPT, DST) | USD | DA: 60 min; RT: 15 min SPP | Single nodal/hub/LZ **SPP** (`+1`, no congestion/loss split for CRRs) | **CRR** (PTP Obligation / PTP Option / Option w/ Refund) — DA `settlement_point_price`: `+(Sink - Source)` | `PeakWD` (5x16 HE 07–22), `PeakWE` (2x16 Sat–Sun + NERC), `OffPeak`, `7x24` | Obligation & Option | Upfront invoice prior to operating period | `VirtualOffer`, `VirtualBid` (DA 60m SPP vs hourly mean of 4x15m RT SPPs), `DAM_PTP` Obligation | Explicit `not_applicable` (energy-only market; capacity booking refused) | Reg-Up, Reg-Down, RRS, ECRS, Non-Spin |
| **MISO** | `fixed_offset`: `-18000` (EST year-round, **no DST**) | USD | DA: 60 min; RT: 60 min | `LMP = Energy + Congestion + Loss` (`+1`) | **FTR** — DA `congestion_component`: `+(Sink - Source)` | `OnPeak` (5x16 HE 07–22 EST ex-NERC), `OffPeak` | Obligation (Option gated by effective tariff version) | Pro-rata over delivery period | `VirtualSupply` (INC), `VirtualDemand` (DEC) | **PRA** (seasonal ZRC MW-day) | Regulation, Spinning, Supplemental, Short-Term Reserve, Ramp |
| **CAISO** | `iana`: `America/Los_Angeles` (PPT, DST) | USD | DA: 60 min; RT: 15 min (FMM) / 5 min (RTD) | `LMP = Energy + Congestion + Loss` (`+1`) | **CRR** — DA `congestion_component`: `+(Sink - Source)` | `OnPeak` (WECC 6x16 Mon–Sat HE 07–22 ex-NERC), `OffPeak` | Obligation & Option | Per effective CAISO BPM auction invoice rule | `ConvergenceSupply`, `ConvergenceDemand` (DA hourly vs FMM RT) | **RA** (monthly NQC MW) | Reg-Up, Reg-Down, Spinning, Non-Spinning Reserve |
| **NYISO** | `iana`: `America/New_York` (EPT, DST) | USD | DA: 60 min; RT: 60 min | **`LBMP = Energy - Congestion + Loss` (`-1` sign convention!)** | **TCC** — DA `congestion_component`: `-(Sink - Source) = +(Source - Sink)` | `24H` (all hours) | **Obligation only** (Options refused) | Upfront / multi-year installment per NYISO tariff | `VirtualSupply`, `VirtualLoad` (zonal DA vs RT LBMP) | **ICAP** (Strip, Monthly, Spot UCAP MW-month, Summer/Winter) | Regulation, 10-Min Spin, 10-Min Non-Sync, 30-Min Reserve |
| **ISO-NE** | `iana`: `America/New_York` (EPT, DST) | USD | DA: 60 min; RT: 60 min | `LMP = Energy + Congestion + Loss` (`+1`) | **FTR** — DA `congestion_component`: `+(Sink - Source)` | `OnPeak` (5x16 HE 08–23 ex-NERC), `OffPeak` | **Obligation only** (Options refused) | Pro-rata monthly billing | `INC`, `DEC` | **FCM** (CSO MW-month) | Regulation, TMSR, TMNSR, TMOR |
| **SPP** | `iana`: `America/Chicago` (CPT, DST) | USD | DA: 60 min; RT: 60 min | `LMP = Energy + Congestion + Loss` (`+1`) | **TCR** — DA `congestion_component`: `+(Sink - Source)` | `OnPeak` (5x16 HE 07–22 ex-NERC), `OffPeak` | **Obligation only** (Options refused) | Upfront / seasonal auction settlement | `VirtualOffer`, `VirtualBid` | Bilateral / seasonal RA (`centralized_auction = false`) | Reg-Up, Reg-Down, Spinning, Supplemental, Ramp Up/Down |

**Initial executable anchor:** **PJM** and **ERCOT** provide the first end-to-end executable contracts, fixtures, and independent numerical oracles across Slices 1–7 because together they exercise every structural axis: decomposed DA congestion vs. DA SPP settlement, hourly vs. 15-minute RT intervals, pro-rata vs. upfront auction billing, Obligation and Option rights, UTC vs. DAM PTP path virtuals, and centralized capacity (PJM RPM) vs. explicit energy-only refusal (ERCOT). MISO, CAISO, NYISO, ISO-NE, and SPP contracts share the same typed schema and rule engine and are unlocked incrementally with independent synthetic acceptance tests (including MISO zero-DST fixed-EST and NYISO `-1` congestion sign proofs).

---

## 3. Core Architectural Decisions (Owner-Aligned 2026-12-05)

### Decision 1 — Hybrid ISO Market and Versioned Pricing Node Registry

- **ISO Market Contracts in `ref_data`:** Stable market-level definitions (`ref_data.iso_markets`, `ref_data.iso_market_rule_versions`) live inside sealed `ref_data` revisions with exact foreign keys to `ref_data.clock_rules`, `ref_data.currencies`, `ref_data.quantity_specifications`, and `ref_data.calendars`.
- **Pnodes / Settlement Points in a Bitemporal ISO Node Registry:** Real ISOs publish thousands to tens of thousands of pricing nodes (`Pnode`, `CPNode`, `Settlement Point`, `Hub`, `Zone`, `Interface`, `Aggregate`, `Resource Node`) and add, retire, or remap nodes with every monthly/annual FTR or network model update. Storing nodes directly in `ref_data.locations` would require sealing a full `ref_data` catalog revision for every monthly ISO network model update. Instead, `market_data.iso_network_models` and `market_data.iso_pricing_nodes` maintain an immutable, bitemporal registry keyed by `(catalog_id, iso_market_code, network_model_version, node_id)` with explicit effective date bounds, `node_kind`, external ISO identifier (e.g., PJM numeric `pnode_id`, ERCOT `settlementPoint` + `settlementPointType`, NYISO `PTID`), and explicit predecessor/successor remapping rows (`market_data.iso_node_remaps`).
- **Optional Link to `ref_data.locations`:** Major hubs and zones that also trade on bilateral or exchange forward curves bind cleanly via an explicit exact-version link table (`market_data.iso_node_location_links`) so power forward curves, PPAs, and ISO products reference the same physical hub without duplicating geography or inventing ad-hoc string matching.

### Decision 2 — Explicit Multi-Component LMP and ISO Clearing-Price Measures

- Existing `power_data.prices` stores one scalar price (`total_lmp` for PJM; `settlementPointPrice` for ERCOT) and remains unchanged for backward compatibility with existing PPA consumers.
- Slice 1 introduces explicit typed measure storage for ISO interval components (`total_lmp`, `energy_component`, `congestion_component`, `marginal_loss_component`, `settlement_point_price`, `ancillary_clearing_price`) and ISO auction clearing prices (`ftr_nodal_clearing_price`, `ftr_option_path_clearing_price`, `capacity_clearing_price`).
- Each ISO market rule binds the exact measure required by each product. An FTR in PJM reads only DA `congestion_component`; an ERCOT CRR reads only DA `settlement_point_price`. Total LMP is never substituted for congestion, and missing component observations refuse explicitly.
- Where an ISO reports all four LMP components (`total_lmp`, `energy`, `congestion`, `loss`), ingestion verifies the ISO's explicit identity within the ISO's published decimal tolerance (`|total - (energy + sign * congestion + loss)| <= tolerance`) and refuses inconsistent payloads rather than silently repairing them.

### Decision 3 — `Instrument`/`Side` Composition for FTRs / CRRs / TCRs / TCCs (Option A)

Following D417, D516, and the established `Basis cash` pattern in [ppa-phase-c.md](../../ppa-phase-c.md#L30), FTRs compose explicit concrete `Side` subclasses without artificial indirection:

1. **Standard FTR / CRR / TCR / TCC Obligation (Nodal Forward Curves & Nodal Mark-to-Auction):**
   `IsoTransmissionRightInstrument : SidedInstrument` composes ordered `SideMembership` entries (with `UnitQuantity = 1 MW`, `SupportsQuantityScaling = true`):
   - `+1` `IsoNodeCongestionSide(IsoMarket, SinkNode, SettlementMeasure, TouProduct, Term, ValuationPolicy)`
   - `-1` `IsoNodeCongestionSide(IsoMarket, SourceNode, SettlementMeasure, TouProduct, Term, ValuationPolicy)`
   - `-1` `FixedSide(AcquisitionPrice, IsoBillingSchedule)` (zero-cost ARR self-scheduled conversions retain an explicit zero-price `FixedSide` under `acquisition_kind = 'arr_self_schedule_zero_cost'` so acquisition-cost accounting is always uniform and unambiguous).
   - Optional `+1` `IsoFtrFundingAdjustmentSide(IsoMarket, SourceNode, SinkNode, TouProduct, Term, AsymmetricProrationRule)` when `explicit_funding_ratio_v1` is selected (omitted under `target_allocation_unprorated_v1`). Because asymmetric prevailing-vs-counterflow proration depends on the sign of the net path payoff (`Sink - Source`), keeping proration on its own concrete `Side` keeps `IsoNodeCongestionSide` strictly linear and reusable across every path while preserving D417's pure signed-sum `SidedInstrument.PV` contract.
   - **Why this is structurally optimal:**
     - **True D516 cross-path nodal Side reuse:** Every FTR Obligation touching `Node X` (as either sink or source) for the same `(IsoMarket, TouProduct, Term, ValuationPolicy)` references the exact same immutable `IsoNodeCongestionSide(X)` and evaluates `Node X` **once per scenario** in OpenETRM's scenario-local Side cache. Across $P$ paths spanning $N$ unique nodes ($P \gg N$), standard valuation evaluates $O(N)$ floating Sides rather than $O(P)$.
     - **Exact match to ISO auction economics:** In every North American ISO Simultaneous Feasibility Test (SFT) auction, FTR Obligation clearing prices decompose strictly linearly into nodal shadow prices: $\text{ACP}_{\text{Obligation}}(A \to B) = \text{Sign}_{\text{ISO}} \cdot (\text{ACP}_B - \text{ACP}_A)$. Nodal Sides therefore consume both Nodal Forward Curves and Nodal Mark-to-Auction (MTA) clearing prices identically.
     - **Native nodal risk:** Shocking `Node X` flows directly through standard `Side.PV` to every path touching `Node X` with exact signed sensitivity (`+MW` when sink, `-MW` when source).
     - **Note on NYISO sign convention:** The ISO market's `congestion_payoff_sign` (`+1` for PJM/ERCOT/MISO/CAISO/ISO-NE/SPP; `-1` for NYISO) is an explicit `[IdentityField]` on `IsoNodeCongestionSide`, ensuring NYISO's `-(Sink - Source)` cannot be mis-signed.

2. **Explicit Path-Only Spread Obligation (Direct Path Marks Without Nodal Curves):**
   When a desk explicitly quotes a direct corridor forward curve on `(Source -> Sink)` with no nodal curves, OpenETRM's explicit-dependency rule forbids fabricating nodal exposures. Such contracts use:
   - `+1` `IsoPathCongestionSide(IsoMarket, SourceNode, SinkNode, SettlementMeasure, TouProduct, Term, PathValuationPolicy)`
   - `-1` `FixedSide(AcquisitionPrice, IsoBillingSchedule)`
   - Optional `+1` `IsoFtrFundingAdjustmentSide(...)` under `explicit_funding_ratio_v1`.

3. **FTR / CRR Option:**
   Hourly optionality $\sum_{h \in \text{TOU}} \max\bigl(0, \text{Sign}_{\text{ISO}} \cdot (P_{\text{Sink}}(h) - P_{\text{Source}}(h))\bigr)$ is strictly nonlinear and cannot be split into independent Sink and Source Sides; likewise ISO FTR Option auction clearing prices are path-specific. An FTR Option therefore always composes:
   - `+1` `IsoPathCongestionOptionSide(IsoMarket, SourceNode, SinkNode, SettlementMeasure, TouProduct, Term, OptionValuationPolicy)`
   - `-1` `FixedSide(AcquisitionPrice, IsoBillingSchedule)`
   - Optional `+1` `IsoFtrFundingAdjustmentSide(...)` under `explicit_funding_ratio_v1`.

4. **Acquisition Cost via `FixedSide`:**
   Modeling the auction clearing cost (or secondary bilateral purchase/sale price) as a concrete `FixedSide` with an explicit ISO billing schedule (`upfront_auction_invoice_v1` for ERCOT/NYISO/SPP; `pro_rata_monthly_installment_v1` or `pro_rata_daily_installment_v1` for PJM/MISO/ISO-NE/CAISO; `secondary_bilateral_v1` for bilateral transfers) achieves two things simultaneously:
   - Paid vs. unpaid acquisition cost works natively through existing `SidePaymentState` and `TradingPnlAccounting` (an upfront ERCOT CRR invoice marked paid drops unpaid `FixedSide` PV to zero, leaving pure remaining liquidation PV while preserving full P&L history).
   - Two trades holding the same path acquired in different auctions (e.g., Annual vs. Monthly BoPP) at different clearing prices have distinct `FixedSide`s while still sharing the exact same floating `IsoNodeCongestionSide` / `IsoPathCongestionOptionSide` instances via D516.

### Decision 4 — Explicit Valuation Policies and Deterministic Bachelier Spread-Option Model

Every FTR/CRR valuation context binds an explicit versioned valuation policy (never defaulted):

- **Obligation Valuation Policies:**
  - `nodal_congestion_curve_v1`: Live intervals read each node's forward congestion curve (or DA SPP curve in ERCOT); released/ended DA intervals settle to exact captured DA actuals under the ISO's explicit `IntervalActualRule` (e.g., PJM DA normal release replay `pjm_da_normal_release_replay_v1` or captured-at-valuation).
  - `mark_to_auction_nodal_v1`: Unsettled future hours mark to the latest certified ISO nodal auction clearing price ($\text{ACP}_{\text{node}}$) visible at `known_at` covering the matching `(ISO, Node, TOU Class, Period)`, converted to exact hourly rate $\text{ACP}_{\text{node}} / H_{\text{period}}$ over the auction period's exact native DST hour count $H_{\text{period}}$, while released/ended DA hours settle to captured DA actuals. If an auction period is partially elapsed, only remaining unsettled hours receive the MTA rate.
  - `path_spread_curve_v1`: Live intervals read an explicit path-spread forward curve for `(Source -> Sink, Class, Period)`; ended DA hours settle to captured nodal DA spread actuals.

- **Option Valuation Policies (Slice 3):**
  - `mark_to_auction_option_v1`: Unsettled future hours mark to the latest certified path-specific ISO FTR Option auction clearing price $\text{ACP}_{\text{opt}}(A \to B) / H_{\text{period}}$; ended DA hours settle to exact $\max(0, \text{Sign}_{\text{ISO}}(A_{\text{sink}}(h) - A_{\text{source}}(h)))$.
  - `path_option_mark_v1`: Unsettled future hours read an explicit desk path-option forward curve; ended DA hours settle to exact hourly actuals.
  - `bachelier_hourly_spread_option_v1`: Exact closed-form **Bachelier (normal) call at strike $K = 0$** evaluated per unsettled delivery hour $h$ (or per identically-parameterized block when forward spread and normal vol are constant across hours in a block, producing bit-identical results):
    - Let $S_h = \text{Sign}_{\text{ISO}} \cdot (F_{\text{sink}, h} - F_{\text{source}, h})$ be the signed forward congestion spread for hour $h$ (which may be negative, zero, or positive—making lognormal Black-76/Kirk invalid).
    - Let $\tau_h > 0$ be the time from `valuation_at` to the interval's DA clearing/fixing instant under the explicitly pinned day-count convention (`actual_365_fixed_instant_v1`).
    - Let $\sigma_h > 0$ be the annualized normal spread volatility ($\text{USD/MWh}/\sqrt{\text{yr}}$) supplied by one of two explicit volatility-source policies:
      - `path_normal_spread_vol_v1`: directly supplied path spread normal volatility $\sigma_h = \sigma_{\text{path}, h}$;
      - `nodal_normal_vol_with_correlation_v1`: explicitly supplied nodal normal volatilities $(\sigma_{\text{sink}, h}, \sigma_{\text{source}, h})$ and explicit correlation $\rho_h \in [-1, 1]$, giving $\sigma_h = \sqrt{\sigma_{\text{sink}, h}^2 + \sigma_{\text{source}, h}^2 - 2 \rho_h \sigma_{\text{sink}, h} \sigma_{\text{source}, h}}$ (refusing if $\sigma_h = 0$ unless `zero_vol_intrinsic_v1` is explicitly selected, and never silently assuming $\rho = 0$).
    - For $\nu_h = \sigma_h \sqrt{\tau_h} > 0$ and $d_h = S_h / \nu_h$:
      $$C_0(S_h, \sigma_h, \tau_h) = S_h \cdot \Phi(d_h) + \nu_h \cdot \phi(d_h)$$
    - Computed deterministically on project-owned `LatticeDecimal` (30 fractional digits, `HalfEven18` currency rounding at payment aggregation) using `NormalDistribution.Cdf` (`normal_decimal_taylor_bisection_v1`) and a companion deterministic `NormalDistribution.Pdf` using the existing 90-digit `NormalDensity` constant and `Exp` series.
    - Ended/released DA hours settle directly to exact $\max(0, \text{Sign}_{\text{ISO}}(A_{\text{sink}}(h) - A_{\text{source}}(h)))$ with zero model volatility dependency.
    - Option Greeks ($\Delta_{\text{sink}} = +\text{Sign}_{\text{ISO}} \Phi(d_h)$, $\Delta_{\text{source}} = -\text{Sign}_{\text{ISO}} \Phi(d_h)$, $\Gamma$, $\mathcal{V}$) emerge automatically from OpenETRM's standard base/up/down scenario repricing.

### Decision 5 — Separate Target Allocation and Revenue Adequacy / Funding Proration

ISO congestion rent collected in the Day-Ahead market can fall short of (or exceed) the sum of all FTR target allocations:

- **Target Allocation (Contractual Gross Payoff):**
  $$\text{Target}_{m} = Q_{\text{MW}} \sum_{h \in \text{TOU}(m)} \text{Payoff}_h$$
- **Funding / Proration Adjustment (Asymmetric by Flow Direction):**
  - When a period's certified funding ratio $r_m \in [0, 1)$ is less than 100%, **prevailing-flow (positive) target allocations** receive $\text{Adjustment}_m = (r_m - 1) \cdot \text{Target}_m < 0$, whereas **counterflow (negative) target allocations** remain billed at **100%** ($\text{Adjustment}_m = 0$, never reduced by underfunding), under the explicit rule `asymmetric_prevailing_proration_v1`.
  - Subsequent annual surplus reallocations (e.g., PJM end-of-planning-year surplus true-up) or ERCOT CRR Balancing Account distributions are recorded as explicit positive revision/true-up facts linked to the covered period, never overwriting original monthly target allocations.
- **Explicit Valuation Funding Policy:** Forward valuation requires an explicit funding policy on the valuation context:
  - `target_allocation_unprorated_v1` (values 100% of target allocation, zero assumed proration), OR
  - `explicit_funding_ratio_v1` (applies an explicitly supplied, versioned forward funding-ratio factor $r \in (0, 1]$ to positive expected payouts under the ISO's asymmetric rule).
  Both `TargetAllocationPv` and `FundingAdjustmentPv` are reported as distinct, conserved measures alongside `NetPresentValue`.

### Decision 6 — Operating-Day Grouped Virtuals (INC / DEC / UTC / DAM PTP)

Virtual transactions clear daily in the Day-Ahead market and liquidate automatically in Real-Time within 24 hours, often generating hundreds or thousands of hourly cleared blocks per day:

- One `IsoVirtualInstrument : SidedInstrument` represents a participant account's cleared award strip for a single `(IsoMarket, OperatingDate, Node/Path, VirtualKind)`, holding an immutable array of hourly cleared slots over that operating date's exact native DST hours (23, 24, or 25 hours—a single-hour award is simply a 1-slot schedule).
- Each hourly slot carries exact `HourStartUtc`, `HourEndUtc`, `ClearedMw > 0`, and `ClearedDaPrice` (or `ClearedDaSpread` for path virtuals). Because the trade represents one cleared award package with per-hour MW variation, `UnitQuantity = 1` package (`SupportsWholePosition = false`, `SupportsFixedUnitBinding = true` when hourly MWs vary; `SupportsQuantityScaling = true` for uniform-MW virtual strips).
- Grouping by `(OperatingDate, Node/Path, VirtualKind)` keeps blotter, risk, and PostgreSQL compact (24x fewer trade headers per day) while preserving full hourly price/quantity fidelity and DST repeated-hour identity.

### Decision 7 — Strict Separation of Trade Payoffs from Account-Level ISO Settlement Charges

Consistent with [iso-settlement-charges.md](../../iso-settlement-charges.md):

- Individual trades (FTRs, ARRs, Virtuals, Capacity, Ancillary Services, DA/RT Physical Schedules) own their contractual payoffs and schedules.
- Account-, resource-, or system-wide ISO charges (operating reserves/uplift, make-whole allocations, market administration, congestion shortfall allocations, capacity deficiency penalties) are **never** forced onto fabricated trades. They live natively on `settlement_data.iso_accounts` and `settlement_data.iso_statement_lines` (Slice 5), reconciled against trade-level shadow calculators where independently computable and transparently labelled `imported_official_only` or `unmapped` where operator-allocated.

---

## 4. Phased Delivery Slices

### Slice 1 — ISO Market Topology, Versioned Pnode Registry, and Multi-Component LMP / Auction Clearing Prices

**Goal:** Establish the multi-ISO reference/market-data foundation so every downstream product has exact ISO rules, versioned pricing nodes, multi-component DA/RT prices, and certified auction clearing prices.

#### Relational Schema (Additive Migration `0488_iso_topology_and_lmp_components.sql`)
- `ref_data.iso_markets(catalog_id, revision_id, code, name, clock_code, currency_code, energy_quantity_code, power_quantity_code, holiday_calendar_code, da_interval_minutes, rt_interval_minutes, lmp_structure, congestion_payoff_sign, ftr_settlement_measure, ftr_supports_options, ftr_billing_style, capacity_market_kind, ...)` — exact FKs to `ref_data.revisions`, `clock_rules`, `currencies`, `quantity_specifications`, `calendars`; CHECK constraints enforce valid `congestion_payoff_sign IN (1, -1)`, `lmp_structure IN ('energy_congestion_loss', 'single_spp')`, `da_interval_minutes IN (15, 60)`, `rt_interval_minutes IN (5, 15, 60)`.
- `ref_data.iso_market_tou_classes(catalog_id, revision_id, iso_market_code, class_code, name, tou_product_code, applicable_families)` — maps ISO class names (e.g., PJM `24H`/`OnPeak`/`OffPeak`, ERCOT `PeakWD`/`PeakWE`/`OffPeak`/`7x24`, CAISO `OnPeak`/`OffPeak`, NYISO `24H`) to exact `market_data.tou_products` / `TimeOfUse` grids.
- `market_data.iso_network_models(catalog_id, id, iso_reference_catalog_id, iso_reference_revision_id, iso_market_code, model_code, effective_from, effective_to, source_code, actor_id, publication_order)` — immutable versioned ISO network/FTR models.
- `market_data.iso_pricing_nodes(catalog_id, id, network_model_id, iso_market_code, external_node_id, node_code, display_name, node_kind, settlement_point_type, parent_zone_node_id, active_from, active_to, publication_order)` — `node_kind IN ('hub','zone','interface','aggregate','generator','load','bus','resource_node','trading_hub')`.
- `market_data.iso_node_remaps(catalog_id, id, iso_market_code, from_node_id, to_node_id, weight_numerator, weight_denominator, effective_at, reason_code, publication_order)` — explicit node retirement/split/merge lineage (conserving positive rational weights).
- `market_data.iso_node_location_links(catalog_id, id, node_id, reference_catalog_id, reference_revision_id, location_code, publication_order)` — optional exact-version binding between an ISO hub/zone node and `ref_data.locations`.
- `power_data.component_sources` & `power_data.component_prices(batch_id, source_id, starts_at, ends_at, measure_code, price, provider_revision)` — additive multi-component interval capture alongside existing `power_data.prices` (`measure_code IN ('total_lmp','energy_component','congestion_component','marginal_loss_component','settlement_point_price','ancillary_clearing_price')`), with exact ISO component-sum validation (`total = energy + sign * congestion + loss` within explicit source tolerance).
- `market_data.iso_auctions(catalog_id, id, iso_market_code, auction_kind, auction_code, round_number, delivery_from, delivery_to, clearing_known_at, status, publication_order)` and `market_data.iso_auction_clearing_prices(catalog_id, id, auction_id, tou_class_code, right_type, node_id, source_node_id, sink_node_id, clearing_price, price_unit_basis, currency_code, document_sha256, publication_order)` — CHECK enforces `right_type = 'obligation'` has `node_id IS NOT NULL` (nodal shadow price) and `right_type = 'option'` has `(source_node_id, sink_node_id)` non-null (path-specific option clearing price). Hosted-safe `OperatorRetainedFile` import plus `OfficialIsoApi` connector support (reusing D527/D532 provenance and RLS patterns).

#### Managed Domain & Connectors
- `OpenEtrm.MarketData.Iso`: `IsoMarketContract`, `IsoNetworkModel`, `IsoPricingNode`, `IsoLmpComponents`, `IsoAuctionDefinition`, `IsoAuctionClearingPrice`.
- Extend `PowerImportProtocol` and `PowerPriceClient` (opt-in multi-component PJM feed parsing `total_lmp_{da,rt}`, `system_energy_price_{da,rt}`, `congestion_price_{da,rt}`, `marginal_loss_price_{da,rt}`, plus ERCOT DA/RT SPP and hosted-safe file intake for synthetic/operator ISO price & auction clearing files). Existing `power_data.prices` single-scalar PJM/ERCOT jobs remain completely unaffected.

#### UI & API
- `GET/POST /api/iso/markets`, `/api/iso/network-models`, `/api/iso/nodes`, `/api/iso/lmp-components`, `/api/iso/auctions/clearing-prices` (read under `ReadMarketData`; write under `WriteMarketDefinitions`/`SealMarketDefinitions` or `ImportObservations`).
- Presentation-only shared-table views under **Reference Data → Power & ISO Markets** (ISO contracts & node registry) and **Markets → ISO Auctions & LMPs** (multi-component LMP viewer + hosted-safe clearing-price file importer).

#### Acceptance Gate (Slice 1)
- Independent unit & DB checks: all 7 ISO market rules seeded synthetically and validated; MISO fixed-EST (`-18000`) produces exact 24 hours on spring-forward and fall-back dates; PJM/ERCOT produce 23/25 hours on DST transitions; NYISO `-1` congestion sign identity verified; PJM 4-component LMP sum mismatch refuses atomically; nodal vs. option auction clearing price constraints enforced; D238 replay and D375 historical cutoff visibility proven.

---

### Slice 2 — FTRs / CRRs / TCRs / TCCs — Obligations (Core Front-to-Back)

**Goal:** Full front-to-back lifecycle for linear transmission congestion obligations (PJM FTR, ERCOT CRR, MISO FTR, CAISO CRR, NYISO TCC, ISO-NE FTR, SPP TCR) with D417/D516 compliance, nodal Side reuse, all three valuation modes, deterministic scenario risk, daily/monthly DA settlement with funding-ratio tracking, bulk auction award intake, and secondary transfers.

#### Managed Domain (`OpenEtrm.MarketData.Iso.Ftr`)
- `[EconomicDefinition("iso_node_congestion_side_v1")] public sealed record IsoNodeCongestionSide : Side`:
  - `[IdentityField]` properties: `IsoMarketKey`, `NodeId`, `SettlementMeasure`, `CongestionPayoffSign`, `TouProductKey`, `DeliveryFrom`, `DeliveryTo`, `IntervalMinutes`, `Currency`, `UnitQuantity` (`1 MW`), `PaymentRule`, `ValuationPolicy` (`nodal_congestion_curve_v1` | `mark_to_auction_nodal_v1`).
  - Generates exact native interval schedule via `PowerHours.Compile` + `TimeOfUse` over `[DeliveryFrom, DeliveryTo)`.
  - `DependenciesAt(snapshot)` declares only the exact node's forward congestion/SPP curve (or nodal MTA factor) for unsettled intervals; fully fixed past months declare zero live curve dependencies.
  - `PV(SideValuationContext)` resolves each hour via `IntervalPricing.Resolve` (actual captured DA component for released/ended hours; forward curve or exact nodal MTA rate for live hours), applies discounting and `SidePaymentState`.
- `[EconomicDefinition("iso_path_congestion_side_v1")] public sealed record IsoPathCongestionSide : Side`:
  - Used strictly for `path_spread_curve_v1` obligations marked directly by a corridor spread curve (`SourceNodeId`, `SinkNodeId`, zero nodal curve dependency).
- `[EconomicDefinition("iso_ftr_funding_adjustment_side_v1")] public sealed record IsoFtrFundingAdjustmentSide : Side`:
  - Included as an explicit `+1` membership only when `explicit_funding_ratio_v1` is selected; evaluates the asymmetric prevailing-vs-counterflow proration adjustment over the path's net period target allocation so `IsoNodeCongestionSide` stays linear and cross-path reusable.
- `[EconomicDefinition("iso_ftr_obligation_v1")] public sealed record IsoTransmissionRightInstrument : SidedInstrument`:
  - Composes `[+1 IsoNodeCongestionSide(Sink), -1 IsoNodeCongestionSide(Source), -1 FixedSide(AcquisitionCost)]` (nodal / MTA) OR `[+1 IsoPathCongestionSide(Source->Sink), -1 FixedSide(AcquisitionCost)]` (direct path spread), plus optional `+1 IsoFtrFundingAdjustmentSide` under `explicit_funding_ratio_v1`.
  - Validates `SourceNode != SinkNode`, same ISO/clock/currency/TOU/term, ISO market rule admission, and exact D516 invariants (`SupportsQuantityScaling = true`, `InstrumentIdentityMap.Retain`).
  - Trade carries external signed MW quantity (`+MW` long path `Source -> Sink`; `-MW` counterflow / sold position, or explicit short secondary sale) and separate `binding_id`.
- **Funding & Settlement:**
  - `IsoFtrMonthlySettlement`: computes exact monthly `TargetAllocation = MW * sum(Sign * (Actual_sink(h) - Actual_source(h)))`, applies certified period `FundingRatio` under `asymmetric_prevailing_proration_v1` (positive target scaled by `r`, negative target billed 100%), records explicit `FundingAdjustment` and subsequent `SurplusTrueUp` revisions without mutating target allocations.
  - Supports both **Auction Awards** (`primary_auction`, staged bulk CSV/JSON import with explicit account-to-book mapping modeled after D529 STP intake and reviewed atomic booking) and **Secondary Bilateral Transfers** (`secondary_transfer`, with counterparty, legal agreement, and explicit payment terms).

#### Relational Schema (Additive Migration `0489_iso_ftr_obligations.sql`)
- `trading.iso_ftr_sides` (deduplicated atomically by canonical `economic_digest` + full exact equality under lock), `trading.iso_ftr_instruments` (deduplicated atomically under D516), `trading.iso_ftr_memberships`, `trading.iso_ftr_trade_revisions` (per-trade `binding_id`, signed `mw_quantity`, `acquisition_kind`, optional `auction_id`, `external_award_id`, book, legal entity, counterparty/ISO clearing entity).
- `trading.iso_ftr_award_intake_batches` & `trading.iso_ftr_award_intake_rows` (private RLS staging for bulk auction award import + reviewed booking receipts).
- `settlement_data.iso_ftr_funding_factors` (certified monthly/annual ISO funding ratios and surplus true-up announcements by `(iso_market_code, delivery_month, revision)`).
- `settlement_data.iso_ftr_determinations` & `settlement_data.iso_ftr_payments` (target allocation, funding adjustment, surplus true-up, auction-cost installment cash, paid state).

#### UI & API
- `New trade → Power → FTR / CRR` guided booking ticket (single path entry, secondary transfer) + `Markets → ISO Auctions → Award intake` bulk staged importer with preview & atomic review/book.
- Blotter & Position inspection drawer showing path summary, valuation policy, remaining/settled hours, `TargetAllocationPv`, `FundingAdjustmentPv`, `AcquisitionCostPv`, `NetPresentValue`, and monthly/hourly schedule drill-down.
- `Risk` workspace automatically picks up nodal congestion factors and path spread factors through standard `ValuationPortfolio` base/up/down repricing—zero product-specific risk engine branches.

#### Acceptance Gate (Slice 2)
- Independent numerical oracles for:
  - **PJM FTR Obligation** (full month containing a 23-hour spring-forward or 25-hour fall-back DST day, On-Peak vs. 24H, pro-rata monthly auction cost billing, partial-month DA fixing via `pjm_da_normal_release_replay_v1`, 85% monthly funding ratio on prevailing vs. 100% on counterflow, and annual surplus true-up).
  - **ERCOT CRR Obligation** (DA SPP settlement, `PeakWD` vs. `PeakWE`, upfront paid auction invoice removing unpaid `FixedSide` PV while preserving realized/unrealized P&L).
  - **NYISO TCC sign-convention check** (`congestion_payoff_sign = -1` verified against independent arithmetic).
- **Mandatory D516 cross-book & cross-path reuse proof:**
  - Two books holding identical `(PJM, NodeA->NodeB, OnPeak, Term, AcquisitionPrice)` produce same `instrument_id`, distinct `binding_id`s, `UnitValuations == 1` per scenario.
  - Three paths `A->C`, `B->C`, `C->D` across books reuse the single `IsoNodeCongestionSide(C)` once per scenario and produce exact signed nodal deltas on `Node C` (`+MW_AC + MW_BC - MW_CD`).
- Bulk award import idempotency (D238), historical cutoff replay (D375), and book authorization isolation.

---

### Slice 3 — FTR / CRR Options, ARRs, Auction Bid Staging, and ISO Credit Assessment

**Goal:** Complete the congestion-rights lifecycle with nonlinear FTR/CRR Options, Auction Revenue Rights (ARRs) with self-schedule conversion into FTRs, pre-auction bid portfolio staging, and market-specific ISO credit/collateral analytics.

#### Managed Domain
- **FTR / CRR Options (`IsoPathCongestionOptionSide`):**
  - `[EconomicDefinition("iso_path_congestion_option_side_v1")]` composed into `IsoTransmissionRightInstrument` with `-1 FixedSide(AcquisitionCost)`.
  - Admission enforces `iso_market.ftr_supports_options = true` (admits PJM, ERCOT, CAISO; explicitly refuses NYISO TCC, ISO-NE FTR, SPP TCR).
  - Implements `BachelierSpreadCall` (`bachelier_hourly_spread_option_v1`) on project-owned `LatticeDecimal` (`NormalDistribution.Cdf` + new deterministic `NormalDistribution.Pdf`), plus `mark_to_auction_option_v1` and `path_option_mark_v1`.
  - Supports both `path_normal_spread_vol_v1` and `nodal_normal_vol_with_correlation_v1` (with explicit correlation factor $\rho \in [-1, 1]$).
  - Ended/released DA hours settle to exact $\max(0, \text{Sign}_{\text{ISO}}(A_{\text{sink}}(h) - A_{\text{source}}(h)))$.
- **Auction Revenue Rights (`IsoArrInstrument`, `IsoArrSide`):**
  - Represents LSE-allocated ARR entitlements `(IsoMarket, SourceNode, SinkNode, TouClass, DeliveryYear/Period, Stage)` settling to the linked ISO FTR auction clearing price `MW * Sign * (ACP_sink - ACP_source)` (distributed across the delivery period per ISO schedule).
  - Explicit **Self-Schedule Conversion** command (`arr.convert_to_ftr`): converts a declared MW portion (`0 < ConvertedMw <= UnconvertedArrMw`) into a linked `IsoTransmissionRightInstrument` (Obligation) with conserved MW lineage, reducing net cash-settled ARR MW atomically.
- **Pre-Auction Bid Staging & Award Reconciliation:**
  - `trading.iso_auction_bid_portfolios` & `trading.iso_auction_bids` (immutable revisions of submitted price/MW bid blocks per auction round, reconciled against imported Slice 2 award batches to show cleared MW, rejected bids, clearing margin, and credit headroom).
- **ISO FTR Credit & Collateral Assessment (`IIsoCreditMethodology`):**
  - Following the explicit adapter pattern of [margin-adapters.md](../../margin-adapters.md) (`InternalEstimate` provenance, zero silent defaults), implements bounded clean-room calculators for:
    - `pjm_ftr_credit_v1`: per-path historical/MTA exposure plus explicit undiversified / minimum per-MWh floor (`$0.10/MWh` or versioned tariff parameter, passed explicitly from the pinned rule version—never hardcoded silently).
    - `ercot_crr_credit_v1`: forward auction exposure and negative-value obligation credit buffer using explicit certified parameters.

#### Acceptance Gate (Slice 3)
- Independent numerical verification of `BachelierSpreadCall` against high-precision Gauss–Hermite quadrature across negative, zero, and positive forward spreads ($S \in \{-50, -5, 0, +5, +50\}$ USD/MWh), finite-difference Delta/Gamma/Vega checks, and exact convergence to $\max(0, S)$ as $\nu \to 0^+$.
- Market-rule refusal tests confirming NYISO/ISO-NE/SPP reject FTR Option bookings.
- ARR allocation -> partial self-schedule conversion -> FTR Obligation creation conservation proof (`CashArrMw + ConvertedFtrMw == AllocatedArrMw`, rejecting over-conversion).
- Bid-to-award reconciliation and ISO credit estimate reproducibility at historical cutoffs.

---

### Slice 4 — Virtuals and Convergence Bids (INCs, DECs, PJM UTC, ERCOT DAM PTP)

**Goal:** Capture, value (during the live DA-to-RT window), risk-manage, and settle daily virtual supply/demand and path convergence awards across ISOs.

#### Managed Domain (`OpenEtrm.MarketData.Iso.Virtuals`)
- `[EconomicDefinition("iso_virtual_energy_side_v1")] public sealed record IsoVirtualEnergySide : Side`:
  - Covers `INC` / `VirtualSupply` (direction `+1`: receives `DA_Price - RT_Price`) and `DEC` / `VirtualDemand` (direction `-1`: receives `RT_Price - DA_Price`).
  - Immutable hourly award schedule for one `(IsoMarket, OperatingDate, NodeId)` over the operating day's exact 23/24/25 native DST hours (`HourStartUtc`, `HourEndUtc`, `ClearedMw`, `ClearedDaPrice`).
  - **Settlement rule by ISO cadence:**
    - Hourly RT markets (PJM, MISO, NYISO, ISO-NE, SPP): exact hourly RT LMP/LBMP.
    - 15-minute RT markets (ERCOT, CAISO FMM): explicit duration-weighted hourly mean of the four 15-minute RT SPPs/FMM LMPs (`IntervalPricing.Aggregate(..., IntervalAggregation.Hour)`), refusing incomplete 15-minute sets.
- `[EconomicDefinition("iso_virtual_path_side_v1")] public sealed record IsoVirtualPathSide : Side`:
  - Covers **PJM Up-to-Congestion (`UTC`)**: hourly payoff `MW * [(RT_MCC_sink - RT_MCC_source) - (DA_MCC_sink - DA_MCC_source)]` plus optional explicitly versioned marginal-loss component per effective PJM tariff (`pjm_utc_congestion_only_v1` vs. `pjm_utc_congestion_plus_loss_v1`).
  - Covers **ERCOT DAM PTP Obligation (`DAM_PTP`)**: hourly payoff `MW * [(RT_SPP_avg_sink - RT_SPP_avg_source) - (DA_SPP_sink - DA_SPP_source)]`.
- `IsoVirtualInstrument : SidedInstrument`: composes the virtual payoff Side (and explicit cleared-award `FixedSide` for the locked DA leg where separated from RT floating exposure so DA clearing vs. RT settlement cash flows remain inspectable).
- **Live Window Valuation & Risk:** Between DA clearing publication and RT delivery completion, unsettled hours value against explicit RT forward/intraday marks (or explicitly marked DART spread curves), exposing exact live MW delta to RT LMP/SPP; once RT hours end and actuals arrive, settled hours lock to realized DART P&L.
- **Bulk Daily Intake:** Staged CSV/JSON DA cleared-award importer grouping hourly rows into operating-day instruments atomically with D238 idempotency.

#### Relational Schema (Additive Migration `0491_iso_virtuals.sql`)
- `trading.iso_virtual_instruments`, `trading.iso_virtual_hourly_slots`, `trading.iso_virtual_trades`, `trading.iso_virtual_award_intake_batches`, `settlement_data.iso_virtual_determinations`.

#### Acceptance Gate (Slice 4)
- Independent hourly oracles for PJM INC, DEC, and UTC (including 23/25-hour DST operating days and explicit marginal-loss policy toggle) and ERCOT Virtual Offer/Bid and DAM PTP (proving exact 4x15-minute RT SPP aggregation and refusal on missing 15-minute intervals).
- Intraday live DA-to-RT risk repricing check and complete DART P&L bridge (expected vs. realized).

---

### Slice 5 — ISO Settlement Statements, Charge-Code Reconciliation, Resettlements, and Disputes

**Goal:** Deliver the modular ISO settlement statement and charge-code reconciliation engine scoped in [iso-settlement-charges.md](../../iso-settlement-charges.md), wired directly to Slices 2–4 and ready for Slices 6–7.

#### Relational Schema (Additive Migration `0492_iso_settlement_statements.sql`)
- `settlement_data.iso_accounts`: participant legal entity, ISO market, external market-participant/sub-account ID, account role (`ftr_participant`, `virtual_trader`, `generator`, `lse`, `qse`, `scheduling_coordinator`), effective dates.
- `settlement_data.iso_charge_definitions`: exact versioned charge-code catalog per `(iso_market_code, charge_code, rule_version)` recording category (`energy_deviation`, `congestion_ftr`, `ancillary`, `uplift_make_whole`, `capacity`, `administration`), sign convention (`payable_negative` | `credit_positive`), currency, rounding policy, applicable runs (`initial`, `S5`, `S55`, `S180`, `final`, `true_up`), and calculation coverage (`independent_calculator` | `determinant_recalc` | `imported_official_only`).
- `settlement_data.iso_statement_batches` & `settlement_data.iso_statements`: source artifact SHA-256, statement ID, operating period, statement run type, revision number, `predecessor_statement_id`, explicit `revision_semantics IN ('replacement_total', 'incremental_delta')`, publication/knowledge time, invoice due date.
- `settlement_data.iso_statement_lines`: immutable official imported lines retaining native scope (`account`, `resource`, `pnode`, `path`, `ftr_award`), signed official amount, quantity/price determinants, and explicit `unmapped` preservation for unknown charge codes.
- `settlement_data.iso_billing_determinants`: private participant determinants (schedules, awards, meters, ISO-published allocation factors) kept strictly separate from public `power_data` prices.
- `settlement_data.iso_reconciliation_runs` & `settlement_data.iso_reconciliation_variances`: matches shadow estimates from Slices 2–4 (e.g., PJM FTR target allocation & funding charge codes, ERCOT CRR auction/DA settlement charge codes, INC/DEC/UTC/DAM-PTP DA/RT energy & congestion codes) against imported official lines, decomposing variances explicitly into `quantity`, `price`, `funding_proration`, `allocation_factor`, `rule_version`, `timing`, and `rounding`, while marking imported-only charges (e.g., PJM Operating Reserve / uplift, ERCOT RNU) explicitly as `imported_official_only` (never falsely claiming independent verification).
- `settlement_data.iso_disputes`: linked to exact statement line revision, dispute category, claimed delta, filing deadline, supporting evidence digest, and independent resolution state (`open`, `submitted`, `accepted`, `rejected`, `withdrawn`)—kept strictly independent of payment/invoice acceptance states.
- `settlement_data.iso_commercial_obligations` & `settlement_data.iso_payments`: reviewed acceptance of supported obligations, conserved replacement-total vs. incremental-delta net cash calculation (proving zero double-counting across resettlements), and payment allocations.

#### UI & API
- `Settlements → ISO Statements` workspace using shared filterable tables (`renderDataGrid`): statement register, run/resettlement chain comparison, line-level shadow vs. official reconciliation table, explicit coverage badges (`Independently calculated`, `Determinant recalculated`, `Official import only`, `Unmapped charge`), dispute drawer, and reviewed obligation acceptance.

#### Acceptance Gate (Slice 5)
- End-to-end synthetic PJM and ERCOT statement packs containing:
  - Independently calculated FTR + Virtual charge lines alongside an imported-only uplift/admin allocation charge and an unknown charge code.
  - Replacement-total resettlement (`S+55` replacing `S+5`) AND incremental-delta resettlement (`S+180` billing only the delta), proving exact cash conservation and zero double-counting.
  - Mismatched LMP revision / funding-ratio variance decomposition, stale review invalidation when new actuals or statements arrive, independent dispute vs. payment states, duplicate import idempotency (D238), and historical cutoff reproduction (D375).

---

### Slice 6 — ISO Capacity and Ancillary Services

**Goal:** Add first-class trading, valuation, risk, and settlement support for ISO capacity obligations/awards and ancillary service awards.

#### ISO Capacity (`OpenEtrm.MarketData.Iso.Capacity`)
- `[EconomicDefinition("iso_capacity_side_v1")] public sealed record IsoCapacitySide : Side` and `IsoCapacityInstrument : SidedInstrument`:
  - Supports explicit market-specific capacity contracts pinned to `ref_data.iso_markets`:
    - **PJM RPM:** BRA & Incremental Auctions, UCAP MW-day over June 1–May 31 delivery year (exact calendar day counts including leap days), Locational Deliverability Area (LDA) pricing node.
    - **NYISO ICAP:** Strip, Monthly, and Spot auctions, UCAP MW-month, Summer (May–Oct) and Winter (Nov–Apr) capability periods, NYCA/Locality zones.
    - **ISO-NE FCM:** Capacity Supply Obligation (CSO) MW-month by capacity zone.
    - **MISO PRA:** Seasonal Zonal Resource Credit (ZRC) MW-day by Local Resource Zone (LRZ).
    - **CAISO RA:** Monthly Net Qualifying Capacity (NQC) MW bilateral/central agreements.
    - **ERCOT:** Explicitly refused (`capacity_market_not_applicable`)—never silently defaulted.
  - Composes `+1 IsoCapacitySide` (floating/clearing price or accredited delivery value) and `-1 FixedSide` (auction clearing award price or bilateral contract strike), supporting D516 unit reuse across books and standard scenario delta to capacity clearing price curves.
  - Performance incentives/penalties (e.g., PJM Capacity Performance bonus/non-performance charges) reconcile through Slice 5 ISO settlement statements linked by resource/account rather than mutating fixed capacity terms.

#### Ancillary Services (`OpenEtrm.MarketData.Iso.Ancillary`)
- `[EconomicDefinition("iso_ancillary_service_side_v1")] public sealed record IsoAncillaryServiceSide : Side` and `IsoAncillaryServiceInstrument : SidedInstrument`:
  - Explicit service-type catalog per ISO (`reg_up`, `reg_down`, `reg_a`, `reg_d`, `spin_reserve`, `non_spin_reserve`, `ercot_rrs`, `ercot_ecrs`, `supplemental_reserve`, `ramp_up`, `ramp_down`), market timeframe (`DA` | `RT`), reserve zone/node, native interval grid (60m / 15m / 5m), awarded MW, clearing price (`ancillary_clearing_price`), and optional explicit mileage/performance factor series (required for PJM RegD/RegA performance-adjusted settlement; refused if omitted when required by the service rule).
  - Optional explicit foreign-key link to an owned `OperatingFacilities` asset (thermal generator or battery) for co-optimized revenue attribution without conflating ancillary service awards with energy delivery schedules.

#### Relational Schema & Acceptance Gate (Slice 6)
- Additive migration `0493_iso_capacity_and_ancillary.sql` (`trading.iso_capacity_*`, `trading.iso_ancillary_*`, `settlement_data.iso_capacity_determinations`, `settlement_data.iso_ancillary_determinations`).
- Independent numerical checks for PJM RPM leap-year MW-day totals, NYISO ICAP MW-month, ERCOT capacity refusal, PJM RegD capacity+mileage+performance score settlement, ERCOT ECRS/RRS DA clearing vs. Slice 5 statement reconciliation, and D516 cross-book unit reuse.

---

### Slice 7 — DA/RT Physical Energy Schedules, IBTs, and Real-Time Imbalance

**Goal:** Connect organized ISO physical energy operations (generator DA awards, load bids, Internal Bilateral Transactions, external interchanges, and metered RT deviations) to OpenETRM's existing physical power/PPA and operating-facility workflows and Slice 5 settlement reconciliation.

#### Managed Domain (`OpenEtrm.MarketData.Iso.Physical`)
- `IsoEnergyScheduleInstrument : SidedInstrument` composing:
  - `IsoDayAheadAwardSide`: cleared DA energy schedule (`DA_Award_MW * DA_LMP` on native hourly grid).
  - `IsoRealTimeImbalanceSide`: real-time deviation settlement (`(Metered_MWh - DA_Award_MWh) * RT_LMP` or 15-minute ERCOT RT SPP, consuming existing `IntervalQuantities` / meter finality contracts from [meter-finality.md](../../meter-finality.md)).
- **Internal Bilateral Transactions (IBTs) and External Interchanges:** Explicit hub/node transfer schedules between participant ISO accounts (`source_account`, `sink_account`, `da_or_rt_market`, explicit schedule MW), tracked distinctly from bilateral physical PPAs so neither energy volumes nor cash settlements are double-counted.
- **Link to `OperatingFacilities` and `PpaInstrument`:** Resource-level DA awards and RT meters reference an existing facility/PPA resource ID explicitly (shared quantity observation, independent financial settlement owner per D417 and `docs/physical-lifecycle-design.md`).
- **End-to-End Shadow Settlement Closure:** Feeds DA energy, RT imbalance, and IBT determinants directly into Slice 5's ISO settlement reconciliation engine, closing the full front-to-back ISO power desk loop across all seven product families.

#### Relational Schema & Acceptance Gate (Slice 7)
- Additive migration `0494_iso_physical_schedules_and_imbalance.sql`.
- Independent synthetic cases for a PJM thermal/battery resource (DA schedule + RT deviation + RegD ancillary award + FTR hedge + RPM capacity obligation reconciled on a single multi-line PJM settlement statement with S+5 and S+55 resettlements) and an ERCOT resource (DA hourly award vs. 15-minute metered RT imbalance + CRR + ECRS + DAM PTP reconciled on an ERCOT settlement statement).

---

## 5. Security, Governance, UI, and Operational Contracts

### Authorization and Database Controls
- Every new table in `ref_data`, `market_data`, `power_data`, `trading`, and `settlement_data` is owned by `openetrm_security_owner`, enforces `ENABLE ROW LEVEL SECURITY` and `FORCE ROW LEVEL SECURITY`, carries `BEFORE UPDATE OR DELETE` immutability triggers (`market_data.guard_knowledge_receipt()`) on fact/revision tables, and exposes runtime access solely through `SECURITY DEFINER` `security.*` functions validated against `security.has_permission(...)`.
- Permission mapping reuses existing granular permissions without widening any role:
  - ISO market contracts & reference rules: `ReadMarketData` / `WriteReferenceData` / `SealReferenceData`.
  - Network models, Pnodes, LMP components, auction clearing prices, staged award/statement import: `ReadMarketData` / `WriteMarketDefinitions` / `ImportObservations`.
  - FTR, ARR, Virtual, Capacity, Ancillary, and Energy Schedule reads/booking: `ReadTrades` / `BookTrade` / `AmendTrade` (scoped by book & workspace).
  - Valuation & Risk runs: `ReadMarketData` + `ReadTrades` + `RunScenario`.
  - ISO settlement statements, reconciliation, disputes, and obligation acceptance (Slice 5): `ReadSettlementStatements` for reads, with explicit write/review permissions matching the D515/D523 counterparty statements authorization model.

### Presentation-Only GUI Navigation
- **Reference Data:** `Power & ISO Markets` (ISO market contracts, TOU class bindings, network models, Pnodes, node remaps).
- **Markets:** `ISO LMPs & Auctions` (multi-component LMP viewer, hosted-safe clearing-price and award-file importer).
- **Trading → New trade → Power:** `FTR / CRR`, `ARR`, `ISO Virtual`, `ISO Capacity`, `Ancillary Service`, `ISO Energy Schedule` (each added only in the slice that implements its backend contract—never shipping placeholder/inert forms).
- **Risk:** Native integration into existing `Risk`, `P&L`, `Scenarios`, and `VaR` views (plus ISO FTR Credit tab under `Risk → Margin` in Slice 3).
- **Settlements:** `ISO Statements` (Slice 5: statement register, charge-code reconciliation, resettlement chain, disputes, commercial cash acceptance).
- Every view follows OpenETRM UI rules: shared filterable tables (`renderDataGrid`), server-computed totals/summaries, plain domain language (`display-labels.ts`), user-timezone timestamp formatting (`user-time-display.ts`, `zonedInput`/`zonedField`), date-only `UtcPaymentDay` for operating/payment days, and `<details>` "Audit & technical details" blocks for UUIDs, SHA-256 digests, and rule/model versions.

---

## 6. Explicit Boundaries and Non-Goals

To keep each slice focused, auditable, and free of speculative frameworks:

- **No redistributed third-party ISO data or credentials:** All public fixtures, tests, and demos use explicitly synthetic observations, network models, clearing prices, and statements. Connecting live ISO portals/APIs requires operator-supplied credentials and data-usage rights.
- **No DC-OPF / Simultaneous Feasibility Test (SFT) power-flow solver or automated ISO portal bid submission:** Pre-auction bid staging and award reconciliation manage commercial records and credit estimates; transmission power-flow optimization and external ISO portal execution remain outside the core ETRM scope.
- **No silent financial-accounting journal engine:** Slice 5 produces reconciled commercial obligations, payments, and variance evidence compatible with [accounting-policy-boundary.md](../../accounting-policy-boundary.md); GL posting periods, GAAP/IFRS recognition, and hedge accounting remain separate consumers.
- **No speculative plugin framework:** Every ISO market contract, valuation policy, option model, credit rule, and charge calculator is a typed, versioned, statically checked managed implementation added only when its slice has an executable consumer and independent tests.

---

## 7. Slice-by-Slice Verification and Review Matrix

Every slice must pass all of the following before merge:

1. **TDD & Independent Oracles:** Failing behavior tests written first; independent closed-form arithmetic oracles (separate from production valuation/reconciliation algorithms) covering normal days, 23/25-hour DST days, MISO fixed-EST days, NYISO `-1` sign, ERCOT 15-minute aggregation, Bachelier spread-option quadrature/Greeks, asymmetric funding proration, and resettlement conservation.
2. **D417 & D516 Conformance Gates:** Reflection/composition checks verifying `SidedInstrument`/`Side` inheritance, `[EconomicDefinition]`/`[IdentityField]` completeness, atomic booking deduplication, separate `binding_id`s, `InstrumentIdentityMap.Retain`, and cross-book/cross-path `UnitValuations == 1` & shared nodal `Side` reuse proofs.
3. **Database Upgrade, RLS & Temporal Replay Checks:** Fresh migration plus upgrade-from-previous-schema verification, RLS isolation across books/workspaces/roles, D238 retry idempotency, and D375 historical `known_at` cutoff reproduction.
4. **Full End-to-End UI & API Verification:** Browser verification against the isolated preview database confirming plain domain labels, shared filterable tables, user-timezone displays, no browser financial arithmetic, and end-to-end workflows.
5. **Independent Adversarial Review:** Mandatory adversarial review covering authorization, temporal cutoffs, numerical precision, scenario reuse, and resettlement/conservation boundaries before publication, plus synchronized updates to `README.md`, `docs/architecture.md`, `docs/decisions.md`, `docs/plan.md`, `docs/front-to-back-coverage.md`, `docs/power-curve-composition.md`, `docs/iso-settlement-charges.md`, and `docs/verification.md`.
