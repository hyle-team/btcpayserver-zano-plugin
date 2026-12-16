using System.Threading.Tasks;

using BTCPayServer.Abstractions.Contracts;

namespace BTCPayServer.Plugins.Zano.Services;

public sealed class ZanoStoreWalletAccess(ISettingsRepository settings)
{
    private sealed record Approval(bool Allowed);

    private static string Key(string storeId) => $"Zano.SharedWallet.{storeId}";

    public async Task<bool> IsApprovedAsync(string storeId) =>
        !string.IsNullOrEmpty(storeId)
        && (await settings.GetSettingAsync<Approval>(Key(storeId)))?.Allowed == true;

    public Task SetApprovalAsync(string storeId, bool allowed) =>
        settings.UpdateSetting(new Approval(allowed), Key(storeId));
}