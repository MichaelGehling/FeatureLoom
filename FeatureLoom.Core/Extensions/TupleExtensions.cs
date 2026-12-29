using System;

namespace FeatureLoom.Extensions
{
    /// <summary>
    /// Helpers to unpack <see cref="ValueTuple"/> and <see cref="Tuple"/> results into out parameters,
    /// e.g. to use a tuple-returning method in the <c>if (x.TryOut(out var value))</c> pattern.
    /// </summary>
    /// <remarks>The <see cref="Tuple"/> overloads throw <see cref="NullReferenceException"/> for a null tuple.</remarks>
    public static class TupleExtensions
    {
        /// <summary>Returns the first (success) item of the value tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static bool TryOut<P2>(this ValueTuple<bool, P2> tuple, out P2 p2)
        {
            bool p1;
            (p1, p2) = tuple;
            return p1;
        }

        /// <summary>Returns the first (success) item of the value tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static bool TryOut<P2, P3>(this ValueTuple<bool, P2, P3> tuple, out P2 p2, out P3 p3)
        {
            bool p1;
            (p1, p2, p3) = tuple;
            return p1;
        }

        /// <summary>Returns the first (success) item of the value tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static bool TryOut<P2, P3, P4>(this ValueTuple<bool, P2, P3, P4> tuple, out P2 p2, out P3 p3, out P4 p4)
        {
            bool p1;
            (p1, p2, p3, p4) = tuple;
            return p1;
        }

        /// <summary>Returns the first (success) item of the value tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        /// <param name="p5">Item 5 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static bool TryOut<P2, P3, P4, P5>(this ValueTuple<bool, P2, P3, P4, P5> tuple, out P2 p2, out P3 p3, out P4 p4, out P5 p5)
        {
            bool p1;
            (p1, p2, p3, p4, p5) = tuple;
            return p1;
        }

        /// <summary>Returns the first item of the value tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static P1 ReturnOut<P1,P2>(this ValueTuple<P1, P2> tuple, out P2 p2)
        {
            P1 p1;
            (p1, p2) = tuple;
            return p1;
        }

        /// <summary>Returns the first item of the value tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static P1 ReturnOut<P1, P2, P3>(this ValueTuple<P1, P2, P3> tuple, out P2 p2, out P3 p3)
        {
            P1 p1;
            (p1, p2, p3) = tuple;
            return p1;
        }

        /// <summary>Returns the first item of the value tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static P1 ReturnOut<P1, P2, P3, P4>(this ValueTuple<P1, P2, P3, P4> tuple, out P2 p2, out P3 p3, out P4 p4)
        {
            P1 p1;
            (p1, p2, p3, p4) = tuple;
            return p1;
        }

        /// <summary>Returns the first item of the value tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        /// <param name="p5">Item 5 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static P1 ReturnOut<P1, P2, P3, P4, P5>(this ValueTuple<P1, P2, P3, P4, P5> tuple, out P2 p2, out P3 p3, out P4 p4, out P5 p5)
        {
            P1 p1;
            (p1, p2, p3, p4, p5) = tuple;
            return p1;
        }

        /// <summary>Outputs all items of the value tuple.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p1">Item 1 of the tuple.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        public static void AllOut<P1, P2>(this ValueTuple<P1, P2> tuple, out P1 p1, out P2 p2)
        {
            (p1, p2) = tuple;
        }

        /// <summary>Outputs all items of the value tuple.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p1">Item 1 of the tuple.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        public static void AllOut<P1, P2, P3>(this ValueTuple<P1, P2, P3> tuple, out P1 p1, out P2 p2, out P3 p3)
        {
            (p1, p2, p3) = tuple;
        }

        /// <summary>Outputs all items of the value tuple.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p1">Item 1 of the tuple.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        public static void AllOut<P1, P2, P3, P4>(this ValueTuple<P1, P2, P3, P4> tuple, out P1 p1, out P2 p2, out P3 p3, out P4 p4)
        {
            (p1, p2, p3, p4) = tuple;
        }

        /// <summary>Outputs all items of the value tuple.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p1">Item 1 of the tuple.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        /// <param name="p5">Item 5 of the tuple.</param>
        public static void AllOut<P1, P2, P3, P4, P5>(this ValueTuple<P1, P2, P3, P4, P5> tuple, out P1 p1, out P2 p2, out P3 p3, out P4 p4, out P5 p5)
        {
            (p1, p2, p3, p4, p5) = tuple;
        }

        /// <summary>Returns the first (success) item of the tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static bool TryOut<P2>(this Tuple<bool, P2> tuple, out P2 p2)
        {
            bool p1;
            (p1, p2) = tuple;
            return p1;
        }

        /// <summary>Returns the first (success) item of the tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static bool TryOut<P2, P3>(this Tuple<bool, P2, P3> tuple, out P2 p2, out P3 p3)
        {
            bool p1;
            (p1, p2, p3) = tuple;
            return p1;
        }

        /// <summary>Returns the first (success) item of the tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static bool TryOut<P2, P3, P4>(this Tuple<bool, P2, P3, P4> tuple, out P2 p2, out P3 p3, out P4 p4)
        {
            bool p1;
            (p1, p2, p3, p4) = tuple;
            return p1;
        }

        /// <summary>Returns the first (success) item of the tuple and outputs the remaining items.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        /// <param name="p5">Item 5 of the tuple.</param>
        /// <returns>The first item.</returns>
        public static bool TryOut<P2, P3, P4, P5>(this Tuple<bool, P2, P3, P4, P5> tuple, out P2 p2, out P3 p3, out P4 p4, out P5 p5)
        {
            bool p1;
            (p1, p2, p3, p4, p5) = tuple;
            return p1;
        }

        /// <summary>Outputs all items of the tuple.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p1">Item 1 of the tuple.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        public static void AllOut<P1, P2>(this Tuple<P1, P2> tuple, out P1 p1, out P2 p2)
        {
            (p1, p2) = tuple;
        }

        /// <summary>Outputs all items of the tuple.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p1">Item 1 of the tuple.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        public static void AllOut<P1, P2, P3>(this Tuple<P1, P2, P3> tuple, out P1 p1, out P2 p2, out P3 p3)
        {
            (p1, p2, p3) = tuple;
        }

        /// <summary>Outputs all items of the tuple.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p1">Item 1 of the tuple.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        public static void AllOut<P1, P2, P3, P4>(this Tuple<P1, P2, P3, P4> tuple, out P1 p1, out P2 p2, out P3 p3, out P4 p4)
        {
            (p1, p2, p3, p4) = tuple;
        }

        /// <summary>Outputs all items of the tuple.</summary>
        /// <param name="tuple">The tuple to unpack.</param>
        /// <param name="p1">Item 1 of the tuple.</param>
        /// <param name="p2">Item 2 of the tuple.</param>
        /// <param name="p3">Item 3 of the tuple.</param>
        /// <param name="p4">Item 4 of the tuple.</param>
        /// <param name="p5">Item 5 of the tuple.</param>
        public static void AllOut<P1, P2, P3, P4, P5>(this Tuple<P1, P2, P3, P4, P5> tuple, out P1 p1, out P2 p2, out P3 p3, out P4 p4, out P5 p5)
        {
            (p1, p2, p3, p4, p5) = tuple;
        }
    }
}