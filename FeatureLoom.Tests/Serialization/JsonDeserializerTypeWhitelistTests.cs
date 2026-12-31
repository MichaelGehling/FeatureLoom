using FeatureLoom.Helpers;
using System;
using System.Collections.Generic;
using Xunit;

namespace FeatureLoom.Serialization
{
    public class JsonDeserializerTypeWhitelistTests
    {
        public class Box<T>
        {
            public T item;
        }

        public class Allowed
        {
            public int value;
        }

        public class Forbidden
        {
            public int value;
        }

        public struct ForbiddenStruct
        {
            public int value;
        }

        private static JsonDeserializer CreateDeserializer(Action<JsonDeserializer.Settings> configure, bool reject = true)
        {
            var settings = new JsonDeserializer.Settings()
            {
                proposedTypeMode = JsonDeserializer.Settings.ProposedTypeMode.CheckAlways,
                typeWhitelistMode = JsonDeserializer.Settings.TypeWhitelistMode.ForProposedTypesOnly,
                rejectDisallowedProposedTypes = reject,
                rethrowExceptions = false,
                logCatchedExceptions = false
            };
            configure(settings);
            return new JsonDeserializer(settings);
        }

        private static string Propose(Type type, string json = "{}") => $"{{\"$type\":\"{TypeNameHelper.Shared.GetSimplifiedTypeName(type)}\",\"$value\":{json}}}";

        [Theory]
        [InlineData(typeof(Box<int>), "{}", true)]
        [InlineData(typeof(Box<int?>), "{}", true)]
        [InlineData(typeof(Box<object>), "{}", true)]
        [InlineData(typeof(Box<Allowed>), "{}", true)]
        [InlineData(typeof(Box<Allowed[]>), "{}", true)]
        [InlineData(typeof(Box<Box<Allowed>>), "{}", true)]
        [InlineData(typeof(Allowed[]), "[]", true)]
        [InlineData(typeof(Allowed[][]), "[]", true)]
        [InlineData(typeof(object[]), "[]", true)]
        [InlineData(typeof(Box<Forbidden>), "{}", false)]
        [InlineData(typeof(Box<ForbiddenStruct?>), "{}", false)]
        [InlineData(typeof(Box<Forbidden[]>), "{}", false)]
        [InlineData(typeof(Box<Box<Forbidden>>), "{}", false)]
        [InlineData(typeof(Forbidden[]), "[]", false)]
        [InlineData(typeof(Box<Forbidden>[]), "[]", false)]
        [InlineData(typeof(List<Allowed>), "[]", false)]
        public void TypeArgumentsAndElementsMustBeAllowed(Type type, string json, bool allowed)
        {
            using var testContext = TestHelper.PrepareTestContext();
            var deserializer = CreateDeserializer(settings =>
            {
                settings.AddAllowedType(typeof(Box<>));
                settings.AddAllowedType<Allowed>();
            });

            Assert.Equal(allowed, deserializer.TryDeserialize(Propose(type, json), out object value));
            if (allowed) Assert.IsType(type, value);
        }

        [Fact]
        public void ClosedGenericTypeIsAllowedAsItIs()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var deserializer = CreateDeserializer(settings => settings.AddAllowedType<Box<Forbidden>>());

            Assert.True(deserializer.TryDeserialize(Propose(typeof(Box<Forbidden>)), out object value));
            Assert.IsType<Box<Forbidden>>(value);
            Assert.False(deserializer.TryDeserialize(Propose(typeof(Forbidden)), out object _));
            Assert.False(deserializer.TryDeserialize(Propose(typeof(Box<Allowed>)), out object _));
        }

        [Fact]
        public void NamespaceDoesNotAllowForeignTypeArguments()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var deserializer = CreateDeserializer(settings => settings.AddAllowedNamespacePrefix("System.Collections.Generic"));

            Assert.True(deserializer.TryDeserialize(Propose(typeof(List<int>), "[1]"), out object value));
            Assert.Equal(new List<int>() { 1 }, value);
            Assert.False(deserializer.TryDeserialize(Propose(typeof(List<Forbidden>), "[]"), out object _));
        }

        [Fact]
        public void AllowedElementsStillCheckProposedTypesOfTheirValues()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var deserializer = CreateDeserializer(settings => settings.AddAllowedType(typeof(Box<>)));

            Assert.False(deserializer.TryDeserialize(Propose(typeof(Box<object>), "{\"item\":" + Propose(typeof(Forbidden)) + "}"), out object _));
        }

        [Fact]
        public void DisallowedProposalIsOnlyRejectedIfRequested()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var tolerant = CreateDeserializer(_ => { }, reject: false);
            var strict = CreateDeserializer(_ => { });

            foreach (string json in new[] { Propose(typeof(Forbidden), "{\"value\":7}"), "{\"$type\":\"Does.Not.Exist\",\"value\":7}" })
            {
                // Repeated, because the result of the first check is cached.
                for (int i = 0; i < 3; i++)
                {
                    Assert.True(tolerant.TryDeserialize(json, out Allowed value));
                    Assert.Equal(7, value.value);
                    Assert.False(strict.TryDeserialize(json, out Allowed _));
                }
            }
        }

        [Fact]
        public void RejectingHasNoEffectIfProposedTypesAreIgnored()
        {
            using var testContext = TestHelper.PrepareTestContext();
            var deserializer = CreateDeserializer(settings => settings.proposedTypeMode = JsonDeserializer.Settings.ProposedTypeMode.Ignore);

            Assert.True(deserializer.TryDeserialize("{\"$type\":\"Does.Not.Exist\",\"value\":7}", out Allowed value));
            Assert.Equal(7, value.value);
        }
    }
}
