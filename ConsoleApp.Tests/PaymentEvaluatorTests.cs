using System.ComponentModel.DataAnnotations;
using ConsoleApp.Enums;
using ConsoleApp.Models;
using ConsoleApp.Repositories;
using ConsoleApp.Services;
using Moq;

namespace ConsoleApp.Tests;

/// <summary>
/// Tests for PaymentEvaluator.EvaluatePaymentAsync.
///
/// Guard nodes (executed in order):
///   N1  – VIP fast path:        skip_risk_checks_for_vip flag AND user.Tier == VIP
///   N2  – Account blocked:       Status == Blocked OR Closed
///   N3  – Admin override:        NOT (allow_admin_override flag AND user.IsAdmin)
///   N4  – Daily limit:           amount >= DailyLimit AND NOT allow_high_value_payments
///   N5  – Cross-currency outer:  (cross-currency AND no flag) OR (cross-currency AND amount>1000 AND score>50)
///   N6  – Cross-currency inner:  CountryRisk==High OR IsVpn OR hasOpenChargeback
///   N7  – Cross-currency deep:   transactionsToday > 2 OR score > 75
///   N8  – Fraud outer:           (score>85 AND High) OR (txns>5 AND score>70)
///   N9  – Fraud override:        user.IsAdmin AND allow_manual_override_for_risky_payments
///   N10 – Large payment outer:   (amount>5000 AND tier!=Premium) OR (amount>10000 AND !Finance)
///   N11 – Large payment inner:   score>60 AND (Medium OR High)
/// </summary>
public class PaymentEvaluatorTests
{
    // -------------------------------------------------------------------------
    // Default "happy path" values used as a baseline for every test.
    // Override only the values relevant to the scenario under test.
    // -------------------------------------------------------------------------
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid TenantId = Guid.NewGuid();

    private readonly Mock<IUserRepository> _userRepo = new();
    private readonly Mock<IAccountRepository> _accountRepo = new();
    private readonly Mock<IRiskService> _riskService = new();
    private readonly Mock<IGeoService> _geoService = new();
    private readonly Mock<IFeatureFlagService> _flagService = new();
    private readonly Mock<IPaymentRepository> _paymentRepo = new();
    private readonly Mock<IChargebackRepository> _chargebackRepo = new();

    /// <summary>
    /// Configures every mock with safe defaults that pass all guards, then
    /// returns the evaluator under test.
    /// </summary>
    private PaymentEvaluator BuildEvaluator(
        User? user = null,
        Account? account = null,
        RiskProfile? risk = null,
        GeoInfo? geo = null,
        IReadOnlyCollection<string>? flags = null,
        int transactionsToday = 0,
        bool hasOpenChargeback = false)
    {
        var resolvedUser = user ?? new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        var resolvedAccount = account ?? new Account(
            Guid.NewGuid(), UserId,
            AccountStatus.Active, "USD", dailyLimit: 10_000m);
        var resolvedRisk = risk ?? new RiskProfile(score: 10);
        var resolvedGeo = geo ?? new GeoInfo("US", CountryRisk.Low, isVpn: false);
        var resolvedFlags = flags ?? Array.Empty<string>();

        _userRepo.Setup(r => r.GetByIdAsync(UserId, It.IsAny<CancellationToken>()))
                 .ReturnsAsync(resolvedUser);

        _accountRepo.Setup(r => r.GetByUserIdAsync(UserId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(resolvedAccount);

        _riskService.Setup(s => s.GetRiskProfileAsync(UserId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(resolvedRisk);

        _geoService.Setup(s => s.ResolveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(resolvedGeo);

        _flagService.Setup(s => s.GetFlagsAsync(resolvedUser.TenantId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(resolvedFlags);

        _paymentRepo.Setup(r => r.CountTodayAsync(UserId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(transactionsToday);

        _paymentRepo.Setup(r => r.RecordAttemptAsync(
                UserId, It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns(Task.CompletedTask);

        _chargebackRepo.Setup(r => r.HasOpenChargebackAsync(UserId, It.IsAny<CancellationToken>()))
                       .ReturnsAsync(hasOpenChargeback);

        return new PaymentEvaluator(
            _userRepo.Object,
            _accountRepo.Object,
            _riskService.Object,
            _geoService.Object,
            _flagService.Object,
            _paymentRepo.Object,
            _chargebackRepo.Object);
    }

    // =========================================================================
    // EXCEPTION GUARDS – null returns from repositories
    // =========================================================================

    [Fact]
    public async Task UserNotFound_ThrowsArgumentException()
    {
        _userRepo.Setup(r => r.GetByIdAsync(UserId, It.IsAny<CancellationToken>()))
                 .ReturnsAsync((User?)null);

        var evaluator = new PaymentEvaluator(
            _userRepo.Object, _accountRepo.Object, _riskService.Object,
            _geoService.Object, _flagService.Object, _paymentRepo.Object, _chargebackRepo.Object);

        await Assert.ThrowsAsync<ArgumentException>(
            () => evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4"));
    }

    [Fact]
    public async Task AccountNotFound_ThrowsValidationException()
    {
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        _userRepo.Setup(r => r.GetByIdAsync(UserId, It.IsAny<CancellationToken>()))
                 .ReturnsAsync(user);
        _accountRepo.Setup(r => r.GetByUserIdAsync(UserId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync((Account?)null);

        var evaluator = new PaymentEvaluator(
            _userRepo.Object, _accountRepo.Object, _riskService.Object,
            _geoService.Object, _flagService.Object, _paymentRepo.Object, _chargebackRepo.Object);

        await Assert.ThrowsAsync<ValidationException>(
            () => evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4"));
    }

    // =========================================================================
    // N1 – VIP FAST PATH
    // Compound: skip_risk_checks_for_vip (C1) AND user.Tier == VIP (C2)
    // MCDC: (T,T)→Approve, (F,T)→fall-through, (T,F)→fall-through
    // =========================================================================

    [Fact]
    public async Task N1_VipUser_WithSkipFlag_ReturnsApproved()
    {
        // C1=T, C2=T → immediate Approve
        var user = new User(UserId, TenantId, UserTier.VIP, isAdmin: false);
        var evaluator = BuildEvaluator(
            user: user,
            flags: new[] { "skip_risk_checks_for_vip" });

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
        _paymentRepo.Verify(r =>
            r.RecordAttemptAsync(It.IsAny<Guid>(), It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task N1_VipUser_WithoutSkipFlag_ContinuesEvaluation()
    {
        // C1=F, C2=T → must fall through (result comes from later guards, here Approve)
        var user = new User(UserId, TenantId, UserTier.VIP, isAdmin: false);
        var evaluator = BuildEvaluator(user: user, flags: Array.Empty<string>());

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
        _paymentRepo.Verify(r =>
            r.RecordAttemptAsync(UserId, 100m, "USD", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task N1_NonVipUser_WithSkipFlag_ContinuesEvaluation()
    {
        // C1=T, C2=F → must fall through (Standard tier, flag present but tier mismatch)
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        var evaluator = BuildEvaluator(user: user, flags: new[] { "skip_risk_checks_for_vip" });

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
        _paymentRepo.Verify(r =>
            r.RecordAttemptAsync(UserId, 100m, "USD", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // =========================================================================
    // N2+N3 – ACCOUNT STATUS / ADMIN OVERRIDE
    // N2: Status == Blocked (C3) OR Closed (C4)
    // N3 (inner negation): NOT (allow_admin_override flag (C5) AND user.IsAdmin (C6))
    // =========================================================================

    [Fact]
    public async Task N2N3_BlockedAccount_NoAdminOverride_ReturnsRejected()
    {
        // C3=T, N3=T → Reject
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Blocked, "USD", 10_000m);
        var evaluator = BuildEvaluator(account: account);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Account is not allowed to make payments", result.Reason);
    }

    [Fact]
    public async Task N2N3_ClosedAccount_NoAdminOverride_ReturnsRejected()
    {
        // C4=T, N3=T → Reject
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Closed, "USD", 10_000m);
        var evaluator = BuildEvaluator(account: account);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Account is not allowed to make payments", result.Reason);
    }

    [Fact]
    public async Task N2N3_BlockedAccount_AdminFlagAndAdminUser_ContinuesEvaluation()
    {
        // C5=T, C6=T → override negates the inner guard; falls through to Approve
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: true);
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Blocked, "USD", 10_000m);
        var evaluator = BuildEvaluator(
            user: user, account: account,
            flags: new[] { "allow_admin_override" });

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N2N3_BlockedAccount_AdminFlag_NonAdminUser_ReturnsRejected()
    {
        // C5=T, C6=F → inner condition still true (MCDC: C6 independently affects result)
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Blocked, "USD", 10_000m);
        var evaluator = BuildEvaluator(
            user: user, account: account,
            flags: new[] { "allow_admin_override" });

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Account is not allowed to make payments", result.Reason);
    }

    [Fact]
    public async Task N2N3_BlockedAccount_NoAdminFlag_AdminUser_ReturnsRejected()
    {
        // C5=F, C6=T → inner condition still true (MCDC: C5 independently affects result)
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: true);
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Blocked, "USD", 10_000m);
        var evaluator = BuildEvaluator(user: user, account: account);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Account is not allowed to make payments", result.Reason);
    }

    // =========================================================================
    // N4 – DAILY LIMIT
    // amount >= DailyLimit (C7) AND NOT allow_high_value_payments (C8)
    // Boundary: >= means the exact limit value fires the guard
    // =========================================================================

    [Fact]
    public async Task N4_AmountEqualToDailyLimit_NoHighValueFlag_ReturnsRejected()
    {
        // Boundary: amount == DailyLimit satisfies >=
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", dailyLimit: 500m);
        var evaluator = BuildEvaluator(account: account);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 500m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Payment exceeds allowed limit", result.Reason);
    }

    [Fact]
    public async Task N4_AmountOneLessThanDailyLimit_ReturnsApproved()
    {
        // Boundary: amount just below daily limit — guard must NOT fire
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", dailyLimit: 500m);
        var evaluator = BuildEvaluator(account: account);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 499m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N4_AmountAboveDailyLimit_WithHighValueFlag_ContinuesEvaluation()
    {
        // C8=F → flag present; guard is bypassed
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", dailyLimit: 500m);
        var evaluator = BuildEvaluator(
            account: account,
            flags: new[] { "allow_high_value_payments" });

        var result = await evaluator.EvaluatePaymentAsync(UserId, 5000m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    // =========================================================================
    // N5/N6/N7 – CROSS-CURRENCY
    //
    // N5 outer (enters inner block when true):
    //   Branch1: currency != baseCurrency AND NOT allow_cross_currency
    //   Branch2: currency != baseCurrency AND amount > 1000 AND risk.Score > 50
    //
    // N6 (enters escalate/reject when true):
    //   CountryRisk==High OR IsVpn OR hasOpenChargeback
    //
    // N7 (Escalate vs Reject):
    //   transactionsToday > 2 OR risk.Score > 75
    // =========================================================================

    [Fact]
    public async Task N5N6N7_CrossCurrency_NoFlag_HighRiskCountry_ManyTransactions_ReturnsEscalated()
    {
        // N5=T(branch1), N6=T(CountryRisk==High), N7=T(txns>2)
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", 10_000m);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var evaluator = BuildEvaluator(
            account: account,
            geo: geo,
            transactionsToday: 3);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "EUR", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Cross-currency payment requires manual review", result.Reason);
    }

    [Fact]
    public async Task N5N6N7_CrossCurrency_NoFlag_HighRiskCountry_HighRiskScore_ReturnsEscalated()
    {
        // N5=T(branch1), N6=T(CountryRisk==High), N7=T(score>75)
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", 10_000m);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 76);
        var evaluator = BuildEvaluator(
            account: account,
            risk: risk,
            geo: geo,
            transactionsToday: 1);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "EUR", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Cross-currency payment requires manual review", result.Reason);
    }

    [Fact]
    public async Task N5N6N7_CrossCurrency_NoFlag_VpnDetected_FewTxns_LowScore_ReturnsRejected()
    {
        // N5=T(branch1), N6=T(IsVpn), N7=F → Reject
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", 10_000m);
        var geo = new GeoInfo("DE", CountryRisk.Low, isVpn: true);
        var risk = new RiskProfile(score: 20);
        var evaluator = BuildEvaluator(
            account: account,
            risk: risk,
            geo: geo,
            transactionsToday: 2);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "EUR", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Cross-currency payment not allowed", result.Reason);
    }

    [Fact]
    public async Task N5N6N7_CrossCurrency_NoFlag_OpenChargeback_FewTxns_LowScore_ReturnsRejected()
    {
        // N5=T(branch1), N6=T(hasOpenChargeback), N7=F → Reject
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", 10_000m);
        var geo = new GeoInfo("DE", CountryRisk.Low, isVpn: false);
        var risk = new RiskProfile(score: 20);
        var evaluator = BuildEvaluator(
            account: account,
            risk: risk,
            geo: geo,
            transactionsToday: 1,
            hasOpenChargeback: true);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "EUR", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Cross-currency payment not allowed", result.Reason);
    }

    [Fact]
    public async Task N5N6_CrossCurrency_NoFlag_LowRiskGeo_NoVpn_NoChargeback_ContinuesEvaluation()
    {
        // N5=T(branch1), N6=F → inner block skipped; falls through to Approve
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", 10_000m);
        var geo = new GeoInfo("DE", CountryRisk.Low, isVpn: false);
        var evaluator = BuildEvaluator(
            account: account,
            geo: geo,
            hasOpenChargeback: false);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "EUR", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N5_SameCurrency_SkipsCrossCurrencyGuard_ReturnsApproved()
    {
        // currency == baseCurrency → N5=F entirely
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", 10_000m);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: true);
        var evaluator = BuildEvaluator(
            account: account,
            geo: geo,
            hasOpenChargeback: true,
            transactionsToday: 5);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N5_CrossCurrency_WithAllowFlag_LowRiskScore_SkipsCrossCurrencyGuard()
    {
        // Branch1 false (flag present), Branch2 false (score ≤ 50) → N5=F
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", 10_000m);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 50);
        var evaluator = BuildEvaluator(
            account: account,
            risk: risk,
            geo: geo,
            flags: new[] { "allow_cross_currency" });

        var result = await evaluator.EvaluatePaymentAsync(UserId, 2000m, "EUR", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N5N6N7_CrossCurrency_WithAllowFlag_HighAmountHighRiskScore_HighRiskCountry_ReturnsEscalated()
    {
        // Branch1 false (flag present) but Branch2 true (amount>1000 AND score>50)
        // N6=T (CountryRisk==High), N7=T (txns>2) → Escalate
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", 10_000m);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 51);
        var evaluator = BuildEvaluator(
            account: account,
            risk: risk,
            geo: geo,
            flags: new[] { "allow_cross_currency" },
            transactionsToday: 3);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 1001m, "EUR", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Cross-currency payment requires manual review", result.Reason);
    }

    // =========================================================================
    // N8/N9 – FRAUD DETECTION
    //
    // N8 outer:
    //   SubCond1: risk.Score > 85 AND CountryRisk==High
    //   SubCond2: transactionsToday > 5 AND risk.Score > 70
    //
    // N9 override:
    //   user.IsAdmin AND allow_manual_override_for_risky_payments
    // =========================================================================

    [Fact]
    public async Task N8N9_RiskScore86_HighRiskCountry_NonAdmin_ReturnsFraudRejected()
    {
        // N8=T(SubCond1), N9=F → Reject
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 86);
        var evaluator = BuildEvaluator(risk: risk, geo: geo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Payment flagged as fraudulent", result.Reason);
    }

    [Fact]
    public async Task N8N9_RiskScore86_HighRiskCountry_AdminWithOverrideFlag_ReturnsEscalated()
    {
        // N8=T(SubCond1), N9=T → Escalate
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: true);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 86);
        var evaluator = BuildEvaluator(
            user: user,
            risk: risk,
            geo: geo,
            flags: new[] { "allow_manual_override_for_risky_payments" });

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Privileged override required", result.Reason);
    }

    [Fact]
    public async Task N8_Transactions6_RiskScore71_NonAdmin_ReturnsFraudRejected()
    {
        // N8=T(SubCond2: txns>5 AND score>70), N9=F → Reject
        var risk = new RiskProfile(score: 71);
        var evaluator = BuildEvaluator(risk: risk, transactionsToday: 6);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Payment flagged as fraudulent", result.Reason);
    }

    [Fact]
    public async Task N8_RiskScore85_HighRiskCountry_DoesNotTriggerFraudGuard()
    {
        // Boundary: score == 85 is NOT > 85 → SubCond1=F; SubCond2=F (txns=0) → N8=F
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 85);
        var evaluator = BuildEvaluator(risk: risk, geo: geo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N8_RiskScore86_LowRiskCountry_Transactions5_DoesNotTriggerFraudGuard()
    {
        // SubCond1=F (Low country), SubCond2=F (txns=5 not >5) → N8=F
        var geo = new GeoInfo("US", CountryRisk.Low, isVpn: false);
        var risk = new RiskProfile(score: 86);
        var evaluator = BuildEvaluator(risk: risk, geo: geo, transactionsToday: 5);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N8N9_RiskScore86_HighRiskCountry_AdminWithoutFlag_ReturnsFraudRejected()
    {
        // N8=T, N9: C_override2=F (flag absent) → falls to Reject (MCDC: flag independently matters)
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: true);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 86);
        var evaluator = BuildEvaluator(user: user, risk: risk, geo: geo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Payment flagged as fraudulent", result.Reason);
    }

    [Fact]
    public async Task N8N9_RiskScore86_HighRiskCountry_NonAdminWithFlag_ReturnsFraudRejected()
    {
        // N8=T, N9: C_override1=F (not admin) → Reject (MCDC: IsAdmin independently matters)
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 86);
        var evaluator = BuildEvaluator(
            user: user,
            risk: risk,
            geo: geo,
            flags: new[] { "allow_manual_override_for_risky_payments" });

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Rejected, result.Status);
        Assert.Equal("Payment flagged as fraudulent", result.Reason);
    }

    // =========================================================================
    // N10/N11 – LARGE PAYMENT
    //
    // N10 outer:
    //   SubCond1: amount > 5000 AND user.Tier != Premium
    //   SubCond2: amount > 10000 AND NOT user.HasRole(Finance)
    //
    // N11 inner (Escalate when true):
    //   risk.Score > 60 AND (CountryRisk == Medium OR High)
    //
    // Boundary notes:
    //   amount == 5000 → NOT > 5000 → SubCond1=F
    //   risk.Score == 60 → NOT > 60 → N11=F
    // =========================================================================

    [Fact]
    public async Task N10N11_Amount5001_NonPremiumUser_RiskScore61_MediumRisk_ReturnsEscalated()
    {
        // N10=T(SubCond1), N11=T(score>60, Medium) → Escalate
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        var geo = new GeoInfo("FR", CountryRisk.Medium, isVpn: false);
        var risk = new RiskProfile(score: 61);
        var evaluator = BuildEvaluator(user: user, risk: risk, geo: geo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 5001m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Large payment requires additional approval", result.Reason);
    }

    [Fact]
    public async Task N10N11_Amount5001_NonPremiumUser_RiskScore60_MediumRisk_ReturnsApproved()
    {
        // N10=T(SubCond1), N11=F (score==60, not >60) → RecordAttempt + Approve
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        var geo = new GeoInfo("FR", CountryRisk.Medium, isVpn: false);
        var risk = new RiskProfile(score: 60);
        var evaluator = BuildEvaluator(user: user, risk: risk, geo: geo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 5001m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N10N11_Amount5001_NonPremiumUser_RiskScore61_LowRiskCountry_ReturnsApproved()
    {
        // N10=T(SubCond1), N11=F (CountryRisk==Low, not Medium/High) → Approve
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        var geo = new GeoInfo("US", CountryRisk.Low, isVpn: false);
        var risk = new RiskProfile(score: 61);
        var evaluator = BuildEvaluator(user: user, risk: risk, geo: geo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 5001m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N10N11_Amount10001_PremiumUser_NoFinanceRole_HighRisk_ReturnsEscalated()
    {
        // SubCond1=F (tier==Premium), SubCond2=T (>10000 AND no Finance role), N11=T → Escalate
        // dailyLimit set above the payment amount so N4 does not fire first
        var user = new User(UserId, TenantId, UserTier.Premium, isAdmin: false,
            roles: new[] { Role.User });
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", dailyLimit: 100_000m);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 61);
        var evaluator = BuildEvaluator(user: user, account: account, risk: risk, geo: geo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 10_001m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Escalated, result.Status);
        Assert.Equal("Large payment requires additional approval", result.Reason);
    }

    [Fact]
    public async Task N10_Amount10001_PremiumUser_WithFinanceRole_ReturnsApproved()
    {
        // SubCond1=F (tier==Premium), SubCond2=F (has Finance role) → N10=F → Approve
        // dailyLimit set above the payment amount so N4 does not fire first
        var user = new User(UserId, TenantId, UserTier.Premium, isAdmin: false,
            roles: new[] { Role.Finance });
        var account = new Account(Guid.NewGuid(), UserId, AccountStatus.Active, "USD", dailyLimit: 100_000m);
        var geo = new GeoInfo("US", CountryRisk.Low, isVpn: false);
        var risk = new RiskProfile(score: 61);
        var evaluator = BuildEvaluator(user: user, account: account, risk: risk, geo: geo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 10_001m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    [Fact]
    public async Task N10_Amount5000_NonPremiumUser_DoesNotTriggerLargePaymentGuard()
    {
        // Boundary: amount == 5000 is NOT > 5000 → SubCond1=F; SubCond2=F → N10=F → Approve
        var user = new User(UserId, TenantId, UserTier.Standard, isAdmin: false);
        var geo = new GeoInfo("RU", CountryRisk.High, isVpn: false);
        var risk = new RiskProfile(score: 90);
        // Risk score 90 with High country would trigger N8 (SubCond1), so use Low to avoid it
        var safeGeo = new GeoInfo("US", CountryRisk.Low, isVpn: false);
        var evaluator = BuildEvaluator(user: user, risk: new RiskProfile(score: 61), geo: safeGeo);

        var result = await evaluator.EvaluatePaymentAsync(UserId, 5000m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
    }

    // =========================================================================
    // HAPPY PATH
    // =========================================================================

    [Fact]
    public async Task HappyPath_ValidPayment_AllChecksPassed_ReturnsApprovedAndRecordsAttempt()
    {
        // All guards false; verify RecordAttemptAsync is called exactly once with correct args
        var evaluator = BuildEvaluator();

        var result = await evaluator.EvaluatePaymentAsync(UserId, 100m, "USD", "1.2.3.4");

        Assert.Equal(PaymentDecisionStatus.Approved, result.Status);
        Assert.Null(result.Reason);
        _paymentRepo.Verify(r =>
            r.RecordAttemptAsync(UserId, 100m, "USD", It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
