using System.Collections.Immutable;
using OpenEtrm.Shared.Numerics;

namespace OpenEtrm.MarketData.Crude;

public enum CrudeParcelCostKind { Acquisition = 1, Freight }
public enum CrudeParcelCostState { Missing = 1, Estimate, Actual }
public enum CrudeFreightCoverage { Unselected = 1, NoFreight, SelectedClaims }
public sealed record CrudeParcelCostPolicy(string Implementation, ReferenceKey Currency,
    ReferenceKey Quantity, int DecimalPlaces, CashTieRule TieRule);
public sealed record CrudeParcelCostDispatch(Guid DispatchId, Guid SaleTradeId, int SaleRevision,
    int Ordinal, Quantity Quantity);
public sealed record CrudeParcelCostManifest(Quantity ReceiptQuantity, Quantity ReservedQuantity,
    ImmutableArray<CrudeParcelCostDispatch> Dispatches);
public sealed record CrudeParcelCostComponent(Guid ComponentId, Guid RevisionId, Guid? PredecessorId,
    CrudeParcelCostKind Kind, CrudeParcelCostState State, Money? Amount);
public sealed record CrudeParcelComponentAllocation(CrudeParcelCostComponent Component,
    ImmutableArray<Money> DispatchCosts, Money? RemainingCost);
public sealed record CrudeParcelDispatchCost(Guid DispatchId, Guid SaleTradeId, int SaleRevision,
    int Ordinal, Money? Cost);
public sealed record CrudeParcelCostAssessment(bool Complete, ImmutableArray<string> IncompleteReasons,
    Quantity OwnedQuantity, Quantity AvailableQuantity, Money? Total, Money? RemainingCost,
    ImmutableArray<CrudeParcelComponentAllocation> Components, ImmutableArray<CrudeParcelDispatchCost> Dispatches);
public sealed record CrudeParcelFreightCorrection(Guid ComponentId, Guid PreviousRevisionId, Guid RevisionId,
    Money Total, Money RemainingCost, ImmutableArray<CrudeParcelDispatchCost> Dispatches);
public sealed record CrudeParcelFreightDispatchAdjustment(Guid DispatchId, Guid SaleTradeId, int SaleRevision,
    int Ordinal, Money PreviousCost, Money ReplacementCost, Money Delta);
public sealed record CrudeParcelFreightCorrectionBridge(Guid ComponentId, Guid PreviousRevisionId, Guid RevisionId,
    Money PreviousAmount, Money ReplacementAmount, Money Total, Money PreviousRemainingCost, Money ReplacementRemainingCost,
    Money RemainingCostDelta, ImmutableArray<CrudeParcelFreightDispatchAdjustment> Dispatches);

// Calculation over an explicitly selected manifest. Callers own source admission,
// authority, temporal selection and persistence. No price/FX/source is inferred here.
public static class CrudeParcelCosts
{
    public const string Implementation = "crude_parcel_cost_v1";
    public const int MaximumFreightClaims = 100;
    public const int MaximumDispatches = 10000;
    public const int MaximumAllocationCells = 100000;

    public static CrudeParcelCostAssessment Assess(CrudeParcelCostPolicy policy,
        CrudeParcelCostManifest manifest, CrudeFreightCoverage coverage,
        ImmutableArray<CrudeParcelCostComponent> components)
    {
        RequirePolicy(policy);
        if (components.IsDefault || components.Length > MaximumFreightClaims + 1)
            throw Error("budget", "Cost component count exceeds the supported complete-manifest budget.");
        foreach (var component in components) RequireComponent(policy, component);
        var ordered = RequireManifest(policy, manifest, components.Length);
        if (!Enum.IsDefined(coverage) || components.Count(x => x.Kind == CrudeParcelCostKind.Acquisition) != 1 ||
            components.Select(x => x.ComponentId).Distinct().Count() != components.Length ||
            components.Select(x => x.RevisionId).Distinct().Count() != components.Length ||
            (coverage == CrudeFreightCoverage.SelectedClaims) != components.Any(x => x.Kind == CrudeParcelCostKind.Freight))
            throw Error("coverage", "Select one acquisition component and an explicit, consistent freight coverage.");
        var reasons = ImmutableArray.CreateBuilder<string>();
        if (coverage == CrudeFreightCoverage.Unselected) reasons.Add("freight_coverage_missing");
        var allocations = ImmutableArray.CreateBuilder<CrudeParcelComponentAllocation>();
        foreach (var component in components)
        {
            if (component.State == CrudeParcelCostState.Missing)
                reasons.Add("component_missing:" + component.ComponentId);
            allocations.Add(Allocate(policy, manifest.ReceiptQuantity, ordered, component));
        }
        var complete = reasons.Count == 0;
        var zero = new Money(default(ExactDecimal), policy.Currency);
        var total = components.Aggregate(zero, (sum, c) => c.Amount is null ? sum : sum.Add(c.Amount));
        var remaining = allocations.Aggregate(zero, (sum, c) => c.RemainingCost is null ? sum : sum.Add(c.RemainingCost));
        var dispatchCosts = ordered.Select((d, i) => new CrudeParcelDispatchCost(d.DispatchId, d.SaleTradeId,
            d.SaleRevision, d.Ordinal, complete ? allocations.Aggregate(zero, (sum, a) => sum.Add(a.DispatchCosts[i])) : null)).ToImmutableArray();
        var dispatched = ordered.Aggregate(default(ExactDecimal), (sum, d) => sum + d.Quantity.Amount);
        var owned = manifest.ReceiptQuantity.Amount - dispatched;
        return new(complete, reasons.ToImmutable(), new(owned, policy.Quantity),
            new(owned - manifest.ReservedQuantity.Amount, policy.Quantity), complete ? total : null,
            complete ? remaining : null, allocations.ToImmutable(), dispatchCosts);
    }

    // Both revisions are evaluated on this same quantity manifest. Applying the
    // allocator to the monetary delta would lose predecessor rounding effects.
    public static CrudeParcelFreightCorrection CorrectFreight(CrudeParcelCostPolicy policy,
        CrudeParcelCostManifest manifest, CrudeParcelCostComponent previous, CrudeParcelCostComponent replacement)
    {
        var bridge = ExplainFreightCorrection(policy, manifest, previous, replacement);
        return new(bridge.ComponentId, bridge.PreviousRevisionId, bridge.RevisionId, bridge.Total, bridge.RemainingCostDelta,
            bridge.Dispatches.Select(d => new CrudeParcelDispatchCost(d.DispatchId, d.SaleTradeId, d.SaleRevision, d.Ordinal, d.Delta)).ToImmutableArray());
    }

    public static CrudeParcelFreightCorrectionBridge ExplainFreightCorrection(CrudeParcelCostPolicy policy,
        CrudeParcelCostManifest manifest, CrudeParcelCostComponent previous, CrudeParcelCostComponent replacement)
    {
        RequirePolicy(policy);
        var ordered = RequireManifest(policy, manifest, 2);
        RequireComponent(policy, previous);
        RequireComponent(policy, replacement);
        if (previous.Kind != CrudeParcelCostKind.Freight || replacement.Kind != previous.Kind ||
            previous.ComponentId != replacement.ComponentId || replacement.PredecessorId != previous.RevisionId ||
            replacement.RevisionId == previous.RevisionId || previous.Amount is null || replacement.Amount is null ||
            previous.State == CrudeParcelCostState.Actual && replacement.State != CrudeParcelCostState.Actual)
            throw Error("predecessor", "A freight correction requires the exact known predecessor and a supported replacement.");
        var before = Allocate(policy, manifest.ReceiptQuantity, ordered, previous);
        var after = Allocate(policy, manifest.ReceiptQuantity, ordered, replacement);
        return new(previous.ComponentId, previous.RevisionId, replacement.RevisionId,
            previous.Amount, replacement.Amount, replacement.Amount.Subtract(previous.Amount),
            before.RemainingCost!, after.RemainingCost!, after.RemainingCost!.Subtract(before.RemainingCost!),
            ordered.Select((d, i) => new CrudeParcelFreightDispatchAdjustment(d.DispatchId, d.SaleTradeId, d.SaleRevision,
                d.Ordinal, before.DispatchCosts[i], after.DispatchCosts[i], after.DispatchCosts[i].Subtract(before.DispatchCosts[i]))).ToImmutableArray());
    }

    private static CrudeParcelComponentAllocation Allocate(CrudeParcelCostPolicy policy, Quantity receipt,
        ImmutableArray<CrudeParcelCostDispatch> dispatches, CrudeParcelCostComponent component)
    {
        if (component.Amount is null) return new(component, [], null);
        var format = new AmountFormat(policy.DecimalPlaces, policy.TieRule, false, false);
        var exact = ExactMoney.FromMoney(component.Amount);
        var prior = new Money(default(ExactDecimal), policy.Currency);
        var cumulative = default(ExactDecimal);
        var costs = ImmutableArray.CreateBuilder<Money>(dispatches.Length);
        foreach (var dispatch in dispatches)
        {
            cumulative = cumulative + dispatch.Quantity.Amount;
            var rounded = exact.Scale(new ExactRatio(cumulative.ScaledValue, receipt.Amount.ScaledValue)).ToMoney(format);
            costs.Add(rounded.Subtract(prior));
            prior = rounded;
        }
        return new(component, costs.MoveToImmutable(), component.Amount.Subtract(prior));
    }

    private static void RequirePolicy(CrudeParcelCostPolicy policy)
    {
        if (policy is null || policy.Implementation != Implementation || policy.DecimalPlaces is < 0 or > 12 ||
            policy.TieRule != CashTieRule.ToEven)
            throw Error("policy", "Select the supported cost allocation and explicit minor-unit rounding policy.");
        Money.RequireKey(policy.Currency);
        Money.RequireKey(policy.Quantity);
    }

    private static ImmutableArray<CrudeParcelCostDispatch> RequireManifest(CrudeParcelCostPolicy policy,
        CrudeParcelCostManifest manifest, int componentCount)
    {
        if (manifest is null || manifest.Dispatches.IsDefault || manifest.Dispatches.Length > MaximumDispatches ||
            (long)(manifest.Dispatches.Length + 1) * componentCount > MaximumAllocationCells)
            throw Error("budget", "The complete dispatch/component manifest exceeds the financial calculation budget.");
        if (manifest.ReceiptQuantity is null || manifest.ReservedQuantity is null)
            throw Error("quantity", "Receipt and remaining reservation quantities are required.");
        if (manifest.Dispatches.Any(x => x is null || x.Quantity is null))
            throw Error("dispatch", "Each dispatch must contain its exact identity and quantity.");
        if (manifest.ReceiptQuantity.Specification != policy.Quantity || manifest.ReservedQuantity.Specification != policy.Quantity ||
            manifest.ReceiptQuantity.Amount.CompareTo(default(ExactDecimal)) <= 0 || manifest.ReservedQuantity.Amount.CompareTo(default(ExactDecimal)) < 0)
            throw Error("quantity", "Select a positive whole receipt and nonnegative remaining reservations in the exact quantity specification.");
        var ordered = manifest.Dispatches.OrderBy(x => x.Ordinal).ToImmutableArray();
        if (ordered.Select(x => x.DispatchId).Distinct().Count() != ordered.Length)
            throw Error("dispatch", "Each native dispatch participates once.");
        var total = manifest.ReservedQuantity.Amount;
        for (var i = 0; i < ordered.Length; i++)
        {
            var d = ordered[i];
            if (d.DispatchId == Guid.Empty || d.SaleTradeId == Guid.Empty || d.SaleRevision != 1 || d.Ordinal != i + 1)
                throw Error("dispatch", "Dispatch identity, exact supported sale revision and consecutive retained ordinal are required.");
            if (d.Quantity.Specification != policy.Quantity || d.Quantity.Amount.CompareTo(default(ExactDecimal)) <= 0)
                throw Error("quantity", "A dispatch must have positive quantity in the exact receipt specification.");
            total = total + d.Quantity.Amount;
        }
        if (total.CompareTo(manifest.ReceiptQuantity.Amount) > 0)
            throw Error("quantity", "Dispatches and remaining reservations exceed the owned receipt.");
        return ordered;
    }

    private static void RequireComponent(CrudeParcelCostPolicy policy, CrudeParcelCostComponent component)
    {
        if (component is null || component.ComponentId == Guid.Empty || component.RevisionId == Guid.Empty ||
            component.PredecessorId == Guid.Empty || component.PredecessorId == component.RevisionId ||
            !Enum.IsDefined(component.Kind) || !Enum.IsDefined(component.State) ||
            (component.State == CrudeParcelCostState.Missing) != (component.Amount is null))
            throw Error("component", "A component requires explicit identity, evidence state and amount presence.");
        if (component.Amount is {} amount && (amount.Currency != policy.Currency || amount.Amount.CompareTo(default(ExactDecimal)) < 0 ||
            ExactMoney.FromMoney(amount).ToMoney(new AmountFormat(policy.DecimalPlaces, policy.TieRule, false, false)) != amount))
            throw Error("amount", "Cost components require nonnegative amounts in exact selected currency minor units.");
    }

    private static MarketDataException Error(string code, string message) => new("crude_cost_" + code, message);
}
