using System.Collections.Generic;

namespace FeatureLoom.Serialization;

/// <summary>
/// Sample model of FeatureLoom.Core/Serialization/docs/README.md ("Sample model"), shared by the
/// SerializationDocs* test classes that mirror the snippets of the JSON manual pages.
/// The types are nested so they cannot collide with other test types of this namespace.
/// </summary>
public abstract class SerializationDocsTestBase
{
    public class Order
    {
        public int Id;
        public Customer Customer;
        public Money Total;
        public List<OrderItem> Items = new();
        public string[] Tags;
        private string internalNote;          // private state – round-trips by default

        // Methods are not serialized; they only give the tests access to the private field.
        public void SetInternalNote(string note) => internalNote = note;
        public string GetInternalNote() => internalNote;
    }

    public class Customer { public string Name { get; set; } public string Email { get; set; } }
    public struct Money { public decimal Amount; public string Currency; }
    public class OrderItem { public string Sku; public int Quantity; }

    public interface IShape { }
    public class Circle : IShape { public double Radius; }
    public class Rectangle : IShape { public double Width, Height; }

    protected static Order CreateOrder()
    {
        var order = new Order
        {
            Id = 7,
            Customer = new Customer { Name = "Ann", Email = "ann@example.com" },
            Total = new Money { Amount = 12, Currency = "EUR" },
            Items = { new OrderItem { Sku = "X", Quantity = 2 } },
            Tags = new[] { "a", "b" }
        };
        order.SetInternalNote("vip");
        return order;
    }
}
