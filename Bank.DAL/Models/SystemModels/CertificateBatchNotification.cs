namespace Bank.DAL.Models.SystemModels;

// A row means discovery has finished. Finalization also covers all-success batches.
public sealed class CertificateBatchNotification
{
    public int BatchNo { get; set; }
    public DateTime? FinalizedAt { get; set; }
}

// Pending deliveries survive restarts independently for each SuperAdmin.
public sealed class CertificateBatchDelivery
{
    public int BatchNo { get; set; }
    public Guid UserId { get; set; }
    public int Extracted { get; set; }
    public int Failed { get; set; }
    public int NeedsReview { get; set; }
}
