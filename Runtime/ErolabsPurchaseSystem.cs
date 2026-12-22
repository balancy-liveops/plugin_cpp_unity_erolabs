using System;
using System.Collections.Generic;
using System.Globalization;
using Balancy.Core;
using Balancy.Payments;
using Balancy.Runtime.Core;

namespace Balancy.Platforms.Erolabs
{
    internal sealed class ErolabsPurchaseSystem : IBalancyPaymentSystem
    {
        private readonly ErolabsNetwork _network;
        private bool _initialized;
        internal bool InProgress { get; private set; }

        internal ErolabsPurchaseSystem(ErolabsNetwork network) => _network = network;

        public void Initialize(Action onInitialized, Action<string> onInitializeFailed)
        {
            _initialized = true;
            onInitialized?.Invoke();
        }

        public bool IsInitialized() => _initialized;
        public bool IsPurchasingSupported() => _initialized && _network.AuthenticatedId != null && !_network.IsGuest();

        private static ProductInfo ConvertProduct(Responses.Product product)
        {
            if (product == null) return null;
            return new ProductInfo
            {
                ProductId = product.ProductId,
                StoreSpecificId = product.PlatformProductId,
                Type = (ProductType)product.Type,
                RawProductData = product,
                IsAvailable = true,
                Metadata = new ProductMetadata
                {
                    LocalizedTitle = product.LocalizedName?.Value ?? API.Localization.GetLocalizedValue(product.Name),
                    LocalizedDescription = product.LocalizedDescription?.Value ?? API.Localization.GetLocalizedValue(product.Description),
                    LocalizedPriceString = product.Price.ToString(CultureInfo.InvariantCulture),
                    LocalizedPrice = (decimal)product.Price,
                    IsoCurrencyCode = ""
                }
            };
        }

        public void GetProducts(Action<List<ProductInfo>> callback) =>
            API.GetProducts(data => callback?.Invoke(data.Success ? data.Products?.ConvertAll(ConvertProduct) : null));

        public void GetProduct(string productId, Action<ProductInfo> callback) =>
            API.GetProduct(productId, data => callback?.Invoke(data.Success ? ConvertProduct(data.Product) : null));

        public void PurchaseProduct(Actions.BalancyProductInfo productInfo)
        {
            var userId = _network.AuthenticatedId;
            string error = null;
            if (InProgress) error = "erolabs_purchase_in_progress";
            else if (userId == null) error = "erolabs_login_required";
            else if (_network.IsGuest()) error = "guest_account";
            else if (string.IsNullOrEmpty(productInfo?.ProductId)) error = "product_not_found";
            if (error != null)
            {
                API.FailHardPurchase(productInfo, error);
                return;
            }

            InProgress = true;
            API.GetProduct(productInfo.ProductId, async response =>
            {
                var product = response.Product;
                if (!response.Success || product == null || product.ProductId != productInfo.ProductId)
                {
                    InProgress = false;
                    API.FailHardPurchase(productInfo, response.ErrorMessage ?? "product_not_found");
                    return;
                }

                if (!await _network.RefreshSession())
                {
                    InProgress = false;
                    API.FailHardPurchase(productInfo, "erolabs_login_required");
                    return;
                }

                // The native EroLabs payment path checks the expected user and charges exactly once.
                API.FinalizedHardPurchase(Actions.PurchaseResult.Success, productInfo, new PaymentInfo
                {
                    ProductId = product.ProductId,
                    Price = product.Price,
                    Currency = "",
                    Receipt = "erolabs:" + userId
                }, (_, _) => InProgress = false);
            });
        }

        public void ReportPaymentStatusToBalancy(Actions.BalancyProductInfo productInfo, PurchaseResult result)
        {
            // There are no external receipts to replay. Re-dispatching a success would charge again.
            API.FailHardPurchase(productInfo, result?.ErrorMessage ?? "erolabs_purchase_failed");
        }

        public void FinishTransaction(string productId, string transactionId) { }
        public void ProcessPendingPurchases() { }
        public void RestorePurchases(Action<List<PurchaseResult>> callback) => callback?.Invoke(new List<PurchaseResult>());
        public void GetSubscriptionsInfo(Action<List<SubscriptionInfo>> callback) => callback?.Invoke(new List<SubscriptionInfo>());
    }
}
