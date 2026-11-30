using Kinetic3D.Domain.Entities;

namespace Kinetic3D.Application.Common.Interfaces;

/// <summary>
/// Pushes customers, orders and payments to the Kalo CRM. Every method is fire-and-forget: it returns
/// immediately, never throws, and does nothing when KaloSettings is incomplete. Call it only after
/// SaveChanges has committed.
/// </summary>
public interface IKaloSyncService
{
    void OrderCreated(Order order);
    void OrderPaid(Order order, decimal paidAmount, string transactionRef);
    void CustomRequestCreated(CustomRequest customRequest);
}
