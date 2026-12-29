using FeatureLoom.Collections;
using FeatureLoom.Helpers;
using FeatureLoom.Synchronization;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FeatureLoom.Extensions;

public class OtherExtensionsTests
{
    private class ReflBase
    {
        private int basePrivateField = 1;
        private string BasePrivateProp { get; set; } = "base";
        public int BasePublicField;

        public int GetBasePrivateField() => basePrivateField;
        public string GetBasePrivateProp() => BasePrivateProp;
    }

    private class ReflTarget : ReflBase
    {
        public int IntField;
        public string StringProp { get; set; }
        private long privateField;
        public List<int> ListProp { get; set; }
        public int ReadOnlyProp => 42;
        public int WriteOnlyProp { set { } }
        public int? NullableProp { get; set; }
        public object ObjectField;

        public long GetPrivateField() => privateField;
    }

    [Fact]
    public void TrySetValueUsingReflection_SetsFieldsAndProperties()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget();
        Assert.True(target.TrySetValueUsingReflection("IntField", 5));
        Assert.Equal(5, target.IntField);
        Assert.True(target.TrySetValueUsingReflection("StringProp", "abc"));
        Assert.Equal("abc", target.StringProp);
        Assert.True(target.TrySetValueUsingReflection("privateField", 7L));
        Assert.Equal(7L, target.GetPrivateField());
        Assert.True(target.TrySetValueUsingReflection("BasePublicField", 3));
        Assert.Equal(3, target.BasePublicField);
        Assert.True(target.TrySetValueUsingReflection("NullableProp", 9));
        Assert.Equal(9, target.NullableProp);
        Assert.True(target.TrySetValueUsingReflection("ObjectField", 1.5));
        Assert.Equal(1.5, target.ObjectField);
    }

    [Fact]
    public void TrySetValueUsingReflection_SetsPrivateMembersOfBaseTypes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget();
        Assert.True(target.TrySetValueUsingReflection("basePrivateField", 11));
        Assert.Equal(11, target.GetBasePrivateField());
        Assert.True(target.TrySetValueUsingReflection("BasePrivateProp", "changed"));
        Assert.Equal("changed", target.GetBasePrivateProp());
    }

    [Fact]
    public void TrySetValueUsingReflection_ConvertsConvertibleValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget();
        Assert.True(target.TrySetValueUsingReflection("privateField", 5));
        Assert.Equal(5L, target.GetPrivateField());
        Assert.True(target.TrySetValueUsingReflection("IntField", "123"));
        Assert.Equal(123, target.IntField);
        Assert.True(target.TrySetValueUsingReflection("StringProp", 77));
        Assert.Equal("77", target.StringProp);
    }

    [Fact]
    public void TrySetValueUsingReflection_ReturnsFalseOnFailure()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget { IntField = 1 };
        Assert.False(target.TrySetValueUsingReflection("Missing", 1));
        Assert.False(target.TrySetValueUsingReflection("ReadOnlyProp", 1));
        Assert.False(target.TrySetValueUsingReflection("IntField", "abc"));
        Assert.Equal(1, target.IntField);
        Assert.False(target.TrySetValueUsingReflection("ListProp", new object()));
        Assert.False(target.TrySetValueUsingReflection("IntField", (object)null));
        Assert.False(target.TrySetValueUsingReflection("intfield", 2)); // case-sensitive
    }

    [Fact]
    public void TrySetValueUsingReflection_UsesRuntimeTypeOfValue()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget { ListProp = new List<int>(), StringProp = "x" };
        object list = new List<int> { 1, 2 };
        Assert.True(target.TrySetValueUsingReflection("ListProp", list));
        Assert.Same(list, target.ListProp);

        Assert.True(target.TrySetValueUsingReflection("ListProp", (object)null));
        Assert.Null(target.ListProp);

        Assert.True(target.TrySetValueUsingReflection("StringProp", (object)null));
        Assert.Null(target.StringProp);

        target.NullableProp = 3;
        Assert.True(target.TrySetValueUsingReflection("NullableProp", (object)null));
        Assert.Null(target.NullableProp);
    }

    [Fact]
    public void TryGetValueUsingReflection_GetsFieldsAndProperties()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget { IntField = 5, StringProp = "abc" };
        target.TrySetValueUsingReflection("privateField", 8L);

        Assert.True(target.TryGetValueUsingReflection("IntField", out int intValue));
        Assert.Equal(5, intValue);
        Assert.True(target.TryGetValueUsingReflection("StringProp", out string stringValue));
        Assert.Equal("abc", stringValue);
        Assert.True(target.TryGetValueUsingReflection("privateField", out long longValue));
        Assert.Equal(8L, longValue);
        Assert.True(target.TryGetValueUsingReflection("ReadOnlyProp", out int readOnly));
        Assert.Equal(42, readOnly);
        Assert.True(target.TryGetValueUsingReflection("basePrivateField", out int basePrivate));
        Assert.Equal(1, basePrivate);
        Assert.True(target.TryGetValueUsingReflection("BasePrivateProp", out string basePrivateProp));
        Assert.Equal("base", basePrivateProp);
        Assert.True(target.TryGetValueUsingReflection("IntField", out object boxed));
        Assert.Equal(5, boxed);
    }

    [Fact]
    public void TryGetValueUsingReflection_ConvertsConvertibleValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget { IntField = 5, StringProp = "17" };
        Assert.True(target.TryGetValueUsingReflection("IntField", out long longValue));
        Assert.Equal(5L, longValue);
        Assert.True(target.TryGetValueUsingReflection("IntField", out string stringValue));
        Assert.Equal("5", stringValue);
        Assert.True(target.TryGetValueUsingReflection("StringProp", out int intValue));
        Assert.Equal(17, intValue);
    }

    [Fact]
    public void TryGetValueUsingReflection_ReturnsFalseOnFailure()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget { StringProp = "abc", ListProp = new List<int>() };
        Assert.False(target.TryGetValueUsingReflection("Missing", out int value));
        Assert.Equal(0, value);
        Assert.False(target.TryGetValueUsingReflection("WriteOnlyProp", out value));
        Assert.False(target.TryGetValueUsingReflection("StringProp", out value));
        Assert.False(target.TryGetValueUsingReflection("ListProp", out value));
        Assert.False(target.TryGetValueUsingReflection("NullableProp", out value)); // null can't be an int
    }

    [Fact]
    public void TryGetValueUsingReflection_NullValueIsRetrievedForNullableTargets()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new ReflTarget();
        Assert.True(target.TryGetValueUsingReflection("StringProp", out string stringValue));
        Assert.Null(stringValue);
        Assert.True(target.TryGetValueUsingReflection("ObjectField", out object objectValue));
        Assert.Null(objectValue);
        Assert.True(target.TryGetValueUsingReflection("NullableProp", out int? nullableValue));
        Assert.Null(nullableValue);
    }

    private class GenericHostBase
    {
        private string BasePrivate<T>() => "base:" + typeof(T).Name;
    }

    private class GenericHost : GenericHostBase
    {
        public Type LastRecorded;
        public string Echo<T>(T value) => typeof(T).Name + ":" + value;
        public void Record<T>() => LastRecorded = typeof(T);
        public static string StaticName<T>() => "static:" + typeof(T).Name;
        public string Overloaded<T>(int a) => "1:" + typeof(T).Name;
        public string Overloaded<T>(int a, int b) => "2:" + typeof(T).Name;
        public string Overloaded<T1, T2>(int a) => "1:" + typeof(T1).Name + typeof(T2).Name;
        public string Throwing<T>() => throw new InvalidOperationException("boom");
        private string PrivateGeneric<T>() => "private:" + typeof(T).Name;
    }

    [Fact]
    public void InvokeGenericMethod_InvokesInstanceAndStaticMethods()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var host = new GenericHost();
        Assert.Equal("Int32:5", host.InvokeGenericMethod<string>("Echo", new[] { typeof(int) }, 5));
        Assert.Equal("private:String", host.InvokeGenericMethod<string>("PrivateGeneric", new[] { typeof(string) }));
        Assert.Equal("static:Int32", host.InvokeGenericMethod<string>("StaticName", new[] { typeof(int) }));
        Assert.Equal("static:Int64", typeof(GenericHost).InvokeGenericMethod<string>("StaticName", new[] { typeof(long) }));

        host.InvokeGenericMethod("Record", new[] { typeof(double) });
        Assert.Equal(typeof(double), host.LastRecorded);
    }

    [Fact]
    public void InvokeGenericMethod_SelectsOverloadByParameterCount()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var host = new GenericHost();
        Assert.Equal("1:Int32", host.InvokeGenericMethod<string>("Overloaded", new[] { typeof(int) }, 1));
        Assert.Equal("2:Int32", host.InvokeGenericMethod<string>("Overloaded", new[] { typeof(int) }, 1, 2));
        Assert.Equal("1:Int32String", host.InvokeGenericMethod<string>("Overloaded", new[] { typeof(int), typeof(string) }, 1));
    }

    [Fact]
    public void InvokeGenericMethod_FindsPrivateMethodsOfBaseTypes()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var host = new GenericHost();
        Assert.Equal("base:Int32", host.InvokeGenericMethod<string>("BasePrivate", new[] { typeof(int) }));
    }

    [Fact]
    public void InvokeGenericMethod_Failures()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var host = new GenericHost();
        Assert.Throws<NotSupportedException>(() => host.InvokeGenericMethod<string>("Missing", new[] { typeof(int) }));
        Assert.Throws<NotSupportedException>(() => host.InvokeGenericMethod("Missing", new[] { typeof(int) }));
        Assert.Throws<NotSupportedException>(() => host.InvokeGenericMethod<string>("Echo", new[] { typeof(int), typeof(int) }, 1));
        // Instance methods can't be invoked when a Type is passed.
        Assert.Throws<NotSupportedException>(() => typeof(GenericHost).InvokeGenericMethod<string>("Echo", new[] { typeof(int) }, 1));
        var e = Assert.Throws<TargetInvocationException>(() => host.InvokeGenericMethod<string>("Throwing", new[] { typeof(int) }));
        Assert.IsType<InvalidOperationException>(e.InnerException);
    }

    [Fact]
    public void As_CastsOrReturnsNull()
    {
        using var testContext = TestHelper.PrepareTestContext();

        object str = "abc";
        Assert.Same(str, str.As<string>());
        Assert.Null(((object)5).As<string>());
        Assert.Null(((object)null).As<string>());
    }

    [Fact]
    public void GetTargetOrDefault_ReturnsTargetOrDefault()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var target = new object();
        var fallback = new object();
        Assert.Same(target, new WeakReference<object>(target).GetTargetOrDefault());
        Assert.Null(new WeakReference<object>(null).GetTargetOrDefault());
        Assert.Same(fallback, new WeakReference<object>(null).GetTargetOrDefault(fallback));
        GC.KeepAlive(target);
    }

    [Fact]
    public void IfTrue_SelectsValue()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal("a", true.IfTrue("a", "b"));
        Assert.Equal("b", false.IfTrue("a", "b"));
    }

    [Fact]
    public void InnerOrSelf_ReturnsInnermostException()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var single = new InvalidOperationException();
        Assert.Same(single, single.InnerOrSelf());

        var innermost = new ArgumentException();
        var nested = new Exception("outer", new InvalidOperationException("middle", innermost));
        Assert.Same(innermost, nested.InnerOrSelf());

        var first = new TimeoutException();
        var aggregate = new AggregateException(first, new ArgumentException());
        Assert.Same(first, aggregate.InnerOrSelf());
    }

    [Fact]
    public void TryConvertTo_Type_ConvertsValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(5.TryConvertTo(typeof(long), out object converted));
        Assert.Equal(5L, converted);
        Assert.True("42".TryConvertTo(typeof(int), out converted));
        Assert.Equal(42, converted);
        Assert.True(new TextSegment("x42y", 1, 2).TryConvertTo(typeof(int), out converted));
        Assert.Equal(42, converted);
        Assert.True(1.5.TryConvertTo(typeof(string), out converted, CultureInfo.GetCultureInfo("de-DE")));
        Assert.Equal("1,5", converted);
        Assert.True(1.5.TryConvertTo(typeof(string), out converted, CultureInfo.InvariantCulture));
        Assert.Equal("1.5", converted);
    }

    [Fact]
    public void TryConvertTo_Type_ReturnsFalseOnFailure()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.False("abc".TryConvertTo(typeof(int), out object converted));
        Assert.Null(converted);
        Assert.False(5.TryConvertTo(typeof(List<int>), out converted));
        Assert.Null(converted);
        Assert.False(DateTime.Now.TryConvertTo(typeof(int), out converted));
    }

    [Fact]
    public void TryConvertTo_Type_JsonFallbackUsesTargetType()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True("[1,2,3]".TryConvertTo(typeof(int[]), out object converted));
        Assert.Equal(new[] { 1, 2, 3 }, Assert.IsType<int[]>(converted));

        Assert.True(new TextSegment("[4,5]").TryConvertTo(typeof(List<int>), out converted));
        Assert.Equal(new List<int> { 4, 5 }, Assert.IsType<List<int>>(converted));
    }

    [Fact]
    public void TryConvertTo_Type_SupportsNullableTargets()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(5L.TryConvertTo(typeof(int?), out object converted));
        Assert.Equal(5, converted);
        Assert.True("7".TryConvertTo(typeof(int?), out converted));
        Assert.Equal(7, converted);
    }

    [Fact]
    public void TryConvertTo_Generic_ConvertsValues()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(5.TryConvertTo(out long longValue));
        Assert.Equal(5L, longValue);
        Assert.True("42".TryConvertTo(out int intValue));
        Assert.Equal(42, intValue);
        Assert.True(new TextSegment("x42y", 1, 2).TryConvertTo(out intValue));
        Assert.Equal(42, intValue);
        Assert.True("[1,2]".TryConvertTo(out List<int> list));
        Assert.Equal(new List<int> { 1, 2 }, list);
        Assert.True(1.5.TryConvertTo(out string str, CultureInfo.GetCultureInfo("de-DE")));
        Assert.Equal("1,5", str);
    }

    [Fact]
    public void TryConvertTo_Generic_ReturnsFalseOnFailure()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.False("abc".TryConvertTo(out int intValue));
        Assert.Equal(0, intValue);
        Assert.False(5.TryConvertTo(out List<int> list));
        Assert.Null(list);
    }

    [Fact]
    public void TryConvertTo_Generic_SupportsNullableTargets()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.True(5L.TryConvertTo(out int? nullable));
        Assert.Equal(5, nullable);
        Assert.True("7".TryConvertTo(out nullable));
        Assert.Equal(7, nullable);
    }

    [Theory]
    [InlineData('0', true)]
    [InlineData('5', true)]
    [InlineData('9', true)]
    [InlineData('/', false)]
    [InlineData(':', false)]
    [InlineData('a', false)]
    [InlineData('\u0663', false)] // Arabic-Indic digit three
    [InlineData('\uFF11', false)] // fullwidth digit one
    public void IsAsciiDigit_OnlyAcceptsAsciiDigits(char c, bool expected)
    {
        using var testContext = TestHelper.PrepareTestContext();

        Assert.Equal(expected, c.IsAsciiDigit());
    }

    [Fact]
    public async Task WaitForExited_CompletesImmediatelyWhenUnlocked()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var featureLock = new FeatureLock();
        Task task = featureLock.WaitForExited();
        Assert.True(task.IsCompleted);
        await task;
        Assert.False(featureLock.IsLocked);
    }

    [Fact]
    public async Task WaitForExited_CompletesWhenLockIsReleased()
    {
        using var testContext = TestHelper.PrepareTestContext();

        var featureLock = new FeatureLock();
        Task task;
        using (featureLock.Lock())
        {
            task = featureLock.WaitForExited();
            await Task.Delay(20);
            Assert.False(task.IsCompleted);
        }
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(10_000)));
        await task;
        Assert.False(featureLock.IsLocked);
    }

    [Fact]
    public async Task AwaitCancellation_CompletesSuccessfullyOnCancellation()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var cts = new CancellationTokenSource();
        Task task = cts.Token.AwaitCancellation();
        Assert.False(task.IsCompleted);
        cts.Cancel();
        Assert.Same(task, await Task.WhenAny(task, Task.Delay(10_000)));
        Assert.Equal(TaskStatus.RanToCompletion, task.Status);
    }

    [Fact]
    public void AwaitCancellation_AlreadyCanceledAndNonCancelableTokens()
    {
        using var testContext = TestHelper.PrepareTestContext();

        Task canceled = new CancellationToken(true).AwaitCancellation();
        Assert.True(canceled.Wait(10_000));
        Assert.Equal(TaskStatus.RanToCompletion, canceled.Status);

        Assert.False(CancellationToken.None.AwaitCancellation().IsCompleted);
    }

    [Fact]
    public void AwaitCancellation_ContinuationsDoNotRunInsideCancel()
    {
        using var testContext = TestHelper.PrepareTestContext();

        using var cts = new CancellationTokenSource();
        int testThreadId = Thread.CurrentThread.ManagedThreadId;
        int continuationThreadId = 0;
        Task continuation = cts.Token.AwaitCancellation().ContinueWith(_ => continuationThreadId = Thread.CurrentThread.ManagedThreadId,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        cts.Cancel();
        Assert.True(continuation.Wait(10_000));
        Assert.NotEqual(testThreadId, continuationThreadId);
    }
}
