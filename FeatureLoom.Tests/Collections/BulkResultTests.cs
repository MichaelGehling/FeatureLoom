using System;
using System.Collections.Generic;
using System.Linq;
using FeatureLoom.Helpers;
using Xunit;

namespace FeatureLoom.Collections;

public class BulkResultTests
{
    [Fact]
    public void BulkResult_AddsSuccessAndErrorAndWarning()
    {
        var result = new BulkResult();
        result.AddSuccess("success1");
        result.AddError("error1");
        result.AddWarning("warning1");

        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(1, result.WarningCount);

        Assert.Contains("success1", result.SuccessDescriptions);
        Assert.Contains("error1", result.ErrorDescriptions);
        Assert.Contains("warning1", result.WarningDescriptions);
    }

    [Fact]
    public void BulkResult_ImplicitSuccessWhenNoResults()
    {
        var result = new BulkResult();
        Assert.Equal(1, result.SuccessCount);
        Assert.Empty(result.ErrorDescriptions);
        Assert.Empty(result.WarningDescriptions);
    }

    [Fact]
    public void BulkResult_OnlyErrorsOrWarnings_NoImplicitSuccess()
    {
        var result = new BulkResult();
        result.AddError("error");
        Assert.Equal(0, result.SuccessCount);

        var result2 = new BulkResult();
        result2.AddWarning("warning");
        Assert.Equal(0, result2.SuccessCount);
    }

    [Fact]
    public void BulkResult_LockingDisabled_DoesNotThrow()
    {
        var result = new BulkResult { LockingDisabled = true };
        result.AddSuccess("success");
        result.AddError("error");
        result.AddWarning("warning");
        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(1, result.WarningCount);
    }

    [Fact]
    public void BulkResultT_AddsSuccessErrorWarningAndExtractsDescriptions()
    {
        var result = new BulkResult<int>();
        result.AddSuccess(42, "success");
        result.AddError(13, "error");
        result.AddWarning(7, "warning");

        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(1, result.WarningCount);

        Assert.Contains("success", result.SuccessDescriptions);
        Assert.Contains("error", result.ErrorDescriptions);
        Assert.Contains("warning", result.WarningDescriptions);

        var values = result.GetResultValues(ignoreSuccesses: false, ignoreWarnings: false, ignoreErrors: false).ToArray();
        Assert.Contains(42, values);
        Assert.Contains(13, values);
        Assert.Contains(7, values);
    }

    [Fact]
    public void BulkResultT_ExtractDescriptionFunc_Works()
    {
        var result = new BulkResult<int>();
        result.AddSuccess(99, v => $"Value is {v}");

        Assert.Contains("Value is 99", result.SuccessDescriptions);
    }

    [Fact]
    public void BulkResultT_LockingDisabled_DoesNotThrow()
    {
        var result = new BulkResult<int> { LockingDisabled = true };
        result.AddSuccess(1, "success");
        result.AddError(2, "error");
        result.AddWarning(3, "warning");
        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(1, result.ErrorCount);
        Assert.Equal(1, result.WarningCount);
    }

    [Fact]
    public void BulkResultT_ImplicitSuccessWhenNoResults()
    {
        var result = new BulkResult<int>();
        Assert.Equal(1, result.SuccessCount);
        Assert.Empty(result.ErrorDescriptions);
        Assert.Empty(result.WarningDescriptions);
    }

    [Fact]
    public void Failed_ErrorOnly_FailsRegardlessOfWarningSetting()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var result = new BulkResult();
        result.AddError("e");
        Assert.True(result.Failed(ignoreWarnings: false));
        Assert.True(result.Failed(ignoreWarnings: true));
        Assert.False(result.Succeeded(ignoreWarnings: false));
        Assert.False(result.Succeeded(ignoreWarnings: true));
    }

    [Fact]
    public void Failed_WarningOnly_FailsOnlyIfWarningsAreNotIgnored()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var result = new BulkResult();
        result.AddSuccess();
        result.AddWarning("w");
        Assert.True(result.Failed(ignoreWarnings: false));
        Assert.False(result.Failed(ignoreWarnings: true));
        Assert.False(result.Succeeded(ignoreWarnings: false));
        Assert.True(result.Succeeded(ignoreWarnings: true));
    }

    [Fact]
    public void Succeeded_RequiresAnySuccess()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var empty = new BulkResult();
        Assert.True(empty.Succeeded());
        Assert.False(empty.Failed(ignoreWarnings: false));

        var warningOnly = new BulkResult();
        warningOnly.AddWarning("w");
        Assert.False(warningOnly.Succeeded(ignoreWarnings: true));
    }

    [Fact]
    public void GetResultValues_KeepsDuplicatesAndOrder()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var result = new BulkResult<int>();
        result.AddError(3, "e");
        result.AddWarning(2, "w");
        result.AddSuccess(5);
        result.AddSuccess(5);
        result.AddSuccess("no value");

        Assert.Equal(new[] { 5, 5 }, result.GetResultValues().ToArray());
        Assert.Equal(new[] { 5, 5, 2, 3 }, result.GetResultValues(ignoreSuccesses: false, ignoreWarnings: false, ignoreErrors: false).ToArray());
        Assert.Equal(new[] { 2, 3 }, result.GetResultValues(ignoreSuccesses: true, ignoreWarnings: false, ignoreErrors: false).ToArray());
        Assert.Empty(result.GetResultValues(ignoreSuccesses: true));
    }

    [Fact]
    public void GetResultValues_ReturnsSnapshot()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var result = new BulkResult<int>();
        result.AddSuccess(1);
        var values = result.GetResultValues();
        result.AddSuccess(2);

        Assert.Equal(new[] { 1 }, values.ToArray());
    }

    [Fact]
    public void BulkResultT_AllAddOverloads_ProvideDescriptionsAndValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var result = new BulkResult<int>();
        result.AddSuccess();
        result.AddSuccess("s");
        result.AddSuccess(1, "one");
        result.AddSuccess(2, v => "v" + v);
        result.AddWarning("w");
        result.AddWarning(3, "three");
        result.AddWarning(4, v => "v" + v);
        result.AddError(5, v => "v" + v);
        result.AddError("e");

        Assert.Equal(4, result.SuccessCount);
        Assert.Equal(3, result.WarningCount);
        Assert.Equal(2, result.ErrorCount);
        Assert.Equal(new[] { "s", "one", "v2" }, result.SuccessDescriptions);
        Assert.Equal(new[] { "w", "three", "v4" }, result.WarningDescriptions);
        Assert.Equal(new[] { "v5", "e" }, result.ErrorDescriptions);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, result.GetResultValues(ignoreWarnings: false, ignoreErrors: false));
        Assert.True(result.HasAnySuccess());
        Assert.True(result.HasAnyWarning());
        Assert.True(result.HasAnyError());
    }

    [Fact]
    public void ResultInfo_ExposesValueAndDescription()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var withValue = new BulkResult<int>.ResultInfo(7, v => "v" + v);
        Assert.True(withValue.HasResultValue);
        Assert.Equal(7, withValue.ResultValue);
        Assert.Equal("v7", withValue.ResultDescription);

        var descriptionOnly = new BulkResult<int>.ResultInfo("d");
        Assert.False(descriptionOnly.HasResultValue);
        Assert.Equal("d", descriptionOnly.ResultDescription);

        Assert.Equal("x", new BulkResult.ResultInfo("x").ResultDescription);
    }
}

