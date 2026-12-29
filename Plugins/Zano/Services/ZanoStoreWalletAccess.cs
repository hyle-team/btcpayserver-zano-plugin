using System.Threading.Tasks;

using BTCPayServer.Abstractions.Contracts;

namespace BTCPayServer.Plugins.Zano.Services;

public sealed class ZanoStoreWalletAccess(ISettingsRepository settings)
{
    private sealed record Approval(bool Allowed);

    private static string Key(string storeId) => $"Zano.SharedWallet.{storeId}";

    public async Task<bool> IsApprovedAsync(string storeId) => await GetDecisionAsync(storeId) == true;

    // Null as long as nobody has decided. False means that an admin took the approval away.
    public async Task<bool?> GetDecisionAsync(string storeId) =>
        string.IsNullOrEmpty(storeId) ? null : (await settings.GetSettingAsync<Approval>(Key(storeId)))?.Allowed;

    public Task SetApprovalAsync(string storeId, bool allowed) =>
        settings.UpdateSetting(new Approval(allowed), Key(storeId));
}