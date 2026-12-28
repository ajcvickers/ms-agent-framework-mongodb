namespace CustomerSupport.Web;

/// <summary>
/// The customer who uses this browser window. It stands in for signing in: a real app takes the customer from its authentication.
/// </summary>
public sealed class SignedIn(Shop shop)
{
    private Customer? _customer;

    public async Task<Customer> GetCustomerAsync() => _customer ??= (await shop.GetCustomersAsync())[0];

    public void Change(Customer customer) => _customer = customer;
}
