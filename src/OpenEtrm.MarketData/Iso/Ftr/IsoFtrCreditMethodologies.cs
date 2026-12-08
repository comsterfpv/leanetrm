using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using OpenEtrm.MarketData.Connectors;
using OpenEtrm.MarketData.Margin;

namespace OpenEtrm.MarketData.Iso.Ftr;

public sealed record IsoFtrCreditPositionInput(
    Guid TradeId,
    string TradeReference,
    string IsoMarketCode,
    Guid IsoAccountId,
    string IsoAccountCode,
    IsoFtrRightKind RightKind,
    Guid SourceNodeId,
    Guid SinkNodeId,
    string TouClassCode,
    ExactDecimal SignedMw,
    int RemainingHours,
    ExactDecimal CurrentMtaHourlyRate,
    ExactDecimal HistoricalReferenceHourlyRate,
    ExactDecimal AcquisitionCostRemaining,
    ReferenceKey Currency);

public sealed record PjmFtrCreditParameters(
    string RuleVersion,
    ExactDecimal MinimumPerMwhFloor,
    ExactDecimal UndiversifiedAdderPerMwh,
    ExactDecimal? PostedCollateral = null);

public sealed record ErcotCrrCreditParameters(
    string RuleVersion,
    ExactDecimal FutureAuctionExposureFactor,
    ExactDecimal NegativeObligationBufferMultiplier,
    ExactDecimal MinimumCreditFloorPerMwh,
    ExactDecimal? PostedCollateral = null);

public sealed record IsoFtrCreditPositionLine(
    Guid TradeId,
    string TradeReference,
    IsoFtrRightKind RightKind,
    ExactDecimal SignedMw,
    int RemainingHours,
    ExactDecimal RemainingMwh,
    ExactDecimal MarkValue,
    ExactDecimal HistoricalExposure,
    ExactDecimal FloorComponent,
    ExactDecimal CreditRequirement);

public sealed record IsoFtrCreditAssessmentResult(
    string MethodologyId,
    string RuleVersion,
    MarginMethodFamily MethodFamily,
    MarginResultKind ResultKind,
    bool IsOfficialIsoCreditCall,
    string ProvenanceNotice,
    ReferenceKey Currency,
    ExactDecimal TotalPortfolioCreditRequirement,
    ExactDecimal TotalPathExposureComponent,
    ExactDecimal TotalFloorAndAdderComponent,
    ExactDecimal TotalNegativeObligationBuffer,
    ExactDecimal? PostedCollateral,
    ExactDecimal? CreditHeadroom,
    string InputSha256,
    string OutputSha256,
    ImmutableArray<IsoFtrCreditPositionLine> Positions,
    ImmutableArray<MarginComponentAmount> Components);

public interface IIsoCreditMethodology
{
    string MethodologyId { get; }
    MarginMethodFamily MethodFamily { get; }
    MarginResultKind ResultKind { get; }
}

public sealed class PjmFtrCreditMethodology : IIsoCreditMethodology, IMarginMethodologyAdapter
{
    public const string Id = "pjm_ftr_credit_v1";
    public const string SoftwareVersion = "openetrm-iso-credit/1.0";
    private const string NoticeText =
        "Internal analytical PJM FTR credit estimate computed from booked positions and explicitly supplied tariff rule parameters. Not an official PJM credit call.";

    private static readonly ExactDecimal Zero = ExactDecimal.Parse("0");

    public string MethodologyId => Id;
    public MarginMethodFamily MethodFamily => MarginMethodFamily.IsoPjmFtrCredit;
    public MarginResultKind ResultKind => MarginResultKind.InternalEstimate;

    public MarginAdapterDescriptor Descriptor { get; } = new(
        "iso_pjm_ftr_credit",
        MarginMethodFamily.IsoPjmFtrCredit,
        Id,
        [MarginResultKind.InternalEstimate],
        supportsWhatIf: true,
        requiresExternalEntitlement: false,
        NoticeText);

    public IsoFtrCreditAssessmentResult Assess(
        IReadOnlyList<IsoFtrCreditPositionInput> positions,
        PjmFtrCreditParameters parameters,
        ReferenceKey currency)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(parameters);
        Money.RequireKey(currency);

        if (string.IsNullOrWhiteSpace(parameters.RuleVersion) || parameters.RuleVersion.Length > 64)
            throw new MarketDataException("iso_credit_parameters", "Supply an explicit pinned PJM credit rule version.");
        if (parameters.MinimumPerMwhFloor.CompareTo(Zero) < 0 ||
            parameters.UndiversifiedAdderPerMwh.CompareTo(Zero) < 0 ||
            (parameters.PostedCollateral is { } pc && pc.CompareTo(Zero) < 0))
            throw new MarketDataException("iso_credit_parameters",
                "PJM credit minimum per-MWh floor, undiversified adder, and posted collateral must be nonnegative.");

        var ordered = positions
            .OrderBy(p => p.TradeReference, StringComparer.Ordinal)
            .ThenBy(p => p.TradeId)
            .ToArray();

        var lines = ImmutableArray.CreateBuilder<IsoFtrCreditPositionLine>(ordered.Length);
        var totalExposure = Zero;
        var totalIncrementalFloorAdder = Zero;
        var totalReq = Zero;

        foreach (var pos in ordered)
        {
            if (pos.Currency != currency)
                throw new MarketDataException("iso_credit_currency", "All positions in a credit assessment must share one exact currency.");
            if (pos.RemainingHours < 0)
                throw new MarketDataException("iso_credit_input", "Remaining TOU hours must be nonnegative.");

            var absMw = pos.SignedMw.CompareTo(Zero) >= 0 ? pos.SignedMw : Zero - pos.SignedMw;
            var hrs = ExactDecimal.Parse(pos.RemainingHours.ToString(CultureInfo.InvariantCulture));
            var absMwh = absMw * hrs;
            var signedMwh = pos.SignedMw * hrs;

            var mtaVal = pos.RightKind == IsoFtrRightKind.Option && pos.SignedMw.CompareTo(Zero) > 0
                ? Max(Zero, signedMwh * pos.CurrentMtaHourlyRate)
                : signedMwh * pos.CurrentMtaHourlyRate;

            var histVal = pos.RightKind == IsoFtrRightKind.Option && pos.SignedMw.CompareTo(Zero) > 0
                ? Max(Zero, signedMwh * pos.HistoricalReferenceHourlyRate)
                : signedMwh * pos.HistoricalReferenceHourlyRate;

            var mtaDeficit = Max(Zero, Zero - mtaVal);
            var histDeficit = Max(Zero, pos.AcquisitionCostRemaining - histVal);
            var pathExposure = Max(mtaDeficit, histDeficit);

            var minFloor = absMwh * parameters.MinimumPerMwhFloor;
            var undivAdder = absMwh * parameters.UndiversifiedAdderPerMwh;
            var incrementalFloorAdder = Max(Zero, minFloor - pathExposure) + undivAdder;
            var posReq = pathExposure + incrementalFloorAdder;

            totalExposure += pathExposure;
            totalIncrementalFloorAdder += incrementalFloorAdder;
            totalReq += posReq;

            lines.Add(new IsoFtrCreditPositionLine(
                pos.TradeId, pos.TradeReference, pos.RightKind,
                pos.SignedMw, pos.RemainingHours, absMwh,
                mtaVal, pathExposure, incrementalFloorAdder, posReq));
        }

        ExactDecimal? headroom = parameters.PostedCollateral is { } posted ? posted - totalReq : null;
        var postedText = parameters.PostedCollateral?.ToString() ?? "unposted";
        var headroomText = headroom?.ToString() ?? "unposted";
        var inputSha = ComputeInputHash(Id, parameters.RuleVersion,
            $"{parameters.MinimumPerMwhFloor}|{parameters.UndiversifiedAdderPerMwh}|{postedText}", ordered);
        var outputSha = ComputeOutputHash(Id, totalReq, totalExposure, totalIncrementalFloorAdder, Zero, headroomText);

        var totalNote = parameters.PostedCollateral is { } pCol && headroom is { } hr
            ? $"Total internal PJM FTR credit requirement ({totalReq}); posted collateral {pCol}, headroom {hr}."
            : $"Total internal PJM FTR credit requirement ({totalReq}); no posted collateral limit supplied.";

        ImmutableArray<MarginComponentAmount> components =
        [
            new(ClearingMarginComponent.InitialMargin, ExactMoney.FromMoney(new Money(totalExposure, currency)), "pjm_path_exposure",
                "Per-path historical and mark-to-auction exposure across booked PJM FTR obligations and options."),
            new(ClearingMarginComponent.ConcentrationAddOn, ExactMoney.FromMoney(new Money(totalIncrementalFloorAdder, currency)), "pjm_floor_and_adder",
                $"Incremental minimum per-MWh floor ({parameters.MinimumPerMwhFloor}) above path exposure plus undiversified adder ({parameters.UndiversifiedAdderPerMwh}) under {parameters.RuleVersion}."),
            new(ClearingMarginComponent.MaintenanceMargin, ExactMoney.FromMoney(new Money(totalReq, currency)), "pjm_total_credit",
                totalNote)
        ];

        return new IsoFtrCreditAssessmentResult(
            Id, parameters.RuleVersion, MethodFamily, ResultKind, false, NoticeText,
            currency, totalReq, totalExposure, totalIncrementalFloorAdder, Zero,
            parameters.PostedCollateral, headroom, inputSha, outputSha,
            lines.ToImmutable(), components);
    }

    public Task<MarginAssessmentReceipt> CalculateAsync(MarginCalculationRequest request, CancellationToken ct) =>
        throw new MarketDataException("iso_credit_adapter",
            "Invoke PjmFtrCreditMethodology.Assess with explicit ISO FTR positions and pinned PJM tariff parameters.");

    private static ExactDecimal Max(ExactDecimal a, ExactDecimal b) => a.CompareTo(b) >= 0 ? a : b;

    internal static string ComputeInputHash(string methodId, string ruleVersion, string paramText, IsoFtrCreditPositionInput[] positions)
    {
        var sb = new StringBuilder();
        sb.Append(methodId).Append('|').Append(ruleVersion).Append('|').Append(paramText);
        foreach (var p in positions)
        {
            sb.Append('\n')
              .Append(p.TradeId).Append('|').Append(p.RightKind).Append('|')
              .Append(p.SourceNodeId).Append('|').Append(p.SinkNodeId).Append('|')
              .Append(p.TouClassCode).Append('|').Append(p.SignedMw).Append('|')
              .Append(p.RemainingHours).Append('|').Append(p.CurrentMtaHourlyRate).Append('|')
              .Append(p.HistoricalReferenceHourlyRate).Append('|').Append(p.AcquisitionCostRemaining);
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    internal static string ComputeOutputHash(string methodId, ExactDecimal totalReq, ExactDecimal exposure, ExactDecimal floor, ExactDecimal buffer, string headroomText)
    {
        var payload = $"{methodId}|{totalReq}|{exposure}|{floor}|{buffer}|{headroomText}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }
}

public sealed class ErcotCrrCreditMethodology : IIsoCreditMethodology, IMarginMethodologyAdapter
{
    public const string Id = "ercot_crr_credit_v1";
    public const string SoftwareVersion = "openetrm-iso-credit/1.0";
    private const string NoticeText =
        "Internal analytical ERCOT CRR credit estimate computed from booked positions and explicitly supplied certified parameters. Not an official ERCOT credit call.";

    private static readonly ExactDecimal Zero = ExactDecimal.Parse("0");
    private static readonly ExactDecimal One = ExactDecimal.Parse("1");

    public string MethodologyId => Id;
    public MarginMethodFamily MethodFamily => MarginMethodFamily.IsoErcotCrrCredit;
    public MarginResultKind ResultKind => MarginResultKind.InternalEstimate;

    public MarginAdapterDescriptor Descriptor { get; } = new(
        "iso_ercot_crr_credit",
        MarginMethodFamily.IsoErcotCrrCredit,
        Id,
        [MarginResultKind.InternalEstimate],
        supportsWhatIf: true,
        requiresExternalEntitlement: false,
        NoticeText);

    public IsoFtrCreditAssessmentResult Assess(
        IReadOnlyList<IsoFtrCreditPositionInput> positions,
        ErcotCrrCreditParameters parameters,
        ReferenceKey currency)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(parameters);
        Money.RequireKey(currency);

        if (string.IsNullOrWhiteSpace(parameters.RuleVersion) || parameters.RuleVersion.Length > 64)
            throw new MarketDataException("iso_credit_parameters", "Supply an explicit pinned ERCOT CRR credit rule version.");
        if (parameters.FutureAuctionExposureFactor.CompareTo(Zero) < 0 ||
            parameters.NegativeObligationBufferMultiplier.CompareTo(One) < 0 ||
            parameters.MinimumCreditFloorPerMwh.CompareTo(Zero) < 0 ||
            (parameters.PostedCollateral is { } pc && pc.CompareTo(Zero) < 0))
            throw new MarketDataException("iso_credit_parameters",
                "ERCOT CRR credit requires nonnegative exposure factor, buffer multiplier >= 1, nonnegative per-MWh floor, and nonnegative posted collateral.");

        var ordered = positions
            .OrderBy(p => p.TradeReference, StringComparer.Ordinal)
            .ThenBy(p => p.TradeId)
            .ToArray();

        var lines = ImmutableArray.CreateBuilder<IsoFtrCreditPositionLine>(ordered.Length);
        var totalAuctionExposure = Zero;
        var totalNegObligationBuffer = Zero;
        var totalIncrementalFloor = Zero;
        var totalReq = Zero;

        foreach (var pos in ordered)
        {
            if (pos.Currency != currency)
                throw new MarketDataException("iso_credit_currency", "All positions in a credit assessment must share one exact currency.");
            if (pos.RemainingHours < 0)
                throw new MarketDataException("iso_credit_input", "Remaining TOU hours must be nonnegative.");

            var absMw = pos.SignedMw.CompareTo(Zero) >= 0 ? pos.SignedMw : Zero - pos.SignedMw;
            var hrs = ExactDecimal.Parse(pos.RemainingHours.ToString(CultureInfo.InvariantCulture));
            var absMwh = absMw * hrs;
            var signedMwh = pos.SignedMw * hrs;

            var mtaVal = pos.RightKind == IsoFtrRightKind.Option && pos.SignedMw.CompareTo(Zero) > 0
                ? Max(Zero, signedMwh * pos.CurrentMtaHourlyRate)
                : signedMwh * pos.CurrentMtaHourlyRate;

            var auctionExposure = Max(Zero, pos.AcquisitionCostRemaining) * parameters.FutureAuctionExposureFactor;

            var negDeficit = pos.RightKind == IsoFtrRightKind.Option && pos.SignedMw.CompareTo(Zero) > 0
                ? Zero
                : Max(Zero, Zero - mtaVal);
            var negBuffer = negDeficit * parameters.NegativeObligationBufferMultiplier;
            var minFloor = absMwh * parameters.MinimumCreditFloorPerMwh;
            var incrementalFloor = Max(Zero, minFloor - (auctionExposure + negBuffer));
            var posReq = auctionExposure + negBuffer + incrementalFloor;

            totalAuctionExposure += auctionExposure;
            totalNegObligationBuffer += negBuffer;
            totalIncrementalFloor += incrementalFloor;
            totalReq += posReq;

            lines.Add(new IsoFtrCreditPositionLine(
                pos.TradeId, pos.TradeReference, pos.RightKind,
                pos.SignedMw, pos.RemainingHours, absMwh,
                mtaVal, auctionExposure + negBuffer, incrementalFloor, posReq));
        }

        ExactDecimal? headroom = parameters.PostedCollateral is { } posted ? posted - totalReq : null;
        var postedText = parameters.PostedCollateral?.ToString() ?? "unposted";
        var headroomText = headroom?.ToString() ?? "unposted";
        var inputSha = PjmFtrCreditMethodology.ComputeInputHash(Id, parameters.RuleVersion,
            $"{parameters.FutureAuctionExposureFactor}|{parameters.NegativeObligationBufferMultiplier}|{parameters.MinimumCreditFloorPerMwh}|{postedText}",
            ordered);
        var outputSha = PjmFtrCreditMethodology.ComputeOutputHash(Id, totalReq, totalAuctionExposure, totalIncrementalFloor, totalNegObligationBuffer, headroomText);

        var totalNote = parameters.PostedCollateral is { } pCol && headroom is { } hr
            ? $"Total internal ERCOT CRR credit requirement ({totalReq}); posted collateral {pCol}, headroom {hr}."
            : $"Total internal ERCOT CRR credit requirement ({totalReq}); no posted collateral limit supplied.";

        ImmutableArray<MarginComponentAmount> components =
        [
            new(ClearingMarginComponent.InitialMargin, ExactMoney.FromMoney(new Money(totalAuctionExposure, currency)), "ercot_auction_exposure",
                $"Forward auction exposure with explicit factor {parameters.FutureAuctionExposureFactor}."),
            new(ClearingMarginComponent.LiquidityAddOn, ExactMoney.FromMoney(new Money(totalNegObligationBuffer, currency)), "ercot_neg_obligation_buf",
                $"Negative-value CRR obligation buffer with explicit multiplier {parameters.NegativeObligationBufferMultiplier} (zero for long CRR options)."),
            new(ClearingMarginComponent.ConcentrationAddOn, ExactMoney.FromMoney(new Money(totalIncrementalFloor, currency)), "ercot_min_credit_floor",
                $"Incremental minimum per-MWh floor ({parameters.MinimumCreditFloorPerMwh}) above auction and obligation exposure under {parameters.RuleVersion}."),
            new(ClearingMarginComponent.MaintenanceMargin, ExactMoney.FromMoney(new Money(totalReq, currency)), "ercot_total_credit",
                totalNote)
        ];

        return new IsoFtrCreditAssessmentResult(
            Id, parameters.RuleVersion, MethodFamily, ResultKind, false, NoticeText,
            currency, totalReq, totalAuctionExposure, totalIncrementalFloor, totalNegObligationBuffer,
            parameters.PostedCollateral, headroom, inputSha, outputSha,
            lines.ToImmutable(), components);
    }

    public Task<MarginAssessmentReceipt> CalculateAsync(MarginCalculationRequest request, CancellationToken ct) =>
        throw new MarketDataException("iso_credit_adapter",
            "Invoke ErcotCrrCreditMethodology.Assess with explicit ISO CRR positions and certified ERCOT parameters.");

    private static ExactDecimal Max(ExactDecimal a, ExactDecimal b) => a.CompareTo(b) >= 0 ? a : b;
}
