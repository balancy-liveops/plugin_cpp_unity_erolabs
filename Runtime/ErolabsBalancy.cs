using System;
using System.Globalization;
using System.Threading.Tasks;
using Balancy.Core;
using Balancy.Payments;
using Erolabs.Sdk;
using UnityEngine;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
#endif

namespace Balancy.Platforms.Erolabs
{
    [Serializable]
    public sealed class LocalInfo
    {
        public string language;
        public string region;
        public string Language => language;
        public string Region => region;
    }

    public sealed class ErolabsNetwork
    {
        private static ErolabsNetwork _instance;
        private readonly ErolabsPurchaseSystem _payments;
        private SdkUserProfile? _profile;
        private string _authenticatedId; // EroLabs user that owns the current Balancy session.
        private string _token; // Exchange token the Balancy server received last.
        private bool _busy;
#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] private static extern string BalancyErolabs_Locale();
#endif

        public static ErolabsNetwork ErolabsInstance => _instance ??= new ErolabsNetwork();

        // Statics survive entering play mode when domain reload is disabled.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetInstance() => _instance = null;

        private ErolabsNetwork() => _payments = new ErolabsPurchaseSystem(this);

        // Register from Start, after Unity IAP's RuntimeInitializeOnLoadMethod.
        public void Initialize() => BalancyPaymentManager.SetPaymentSystem(_payments);

        public SdkUserProfile? GetUserInfo() => _profile;
        public bool IsGuest() => _profile?.Guest ?? true;

        internal string AuthenticatedId =>
            !_busy && _profile?.UserId == _authenticatedId && SdkManager.Instance.IsAuthenticated ? _authenticatedId : null;

        public string GameAccountID
        {
            get
            {
                if (_profile == null) return null;
                var customId = Profiles.System?.GeneralInfo?.CustomId;
                return IsGuest() || string.IsNullOrEmpty(customId) ? _profile.Value.UserId : customId;
            }
            set
            {
                var general = Profiles.System?.GeneralInfo;
                if (general != null) general.CustomId = value;
            }
        }

        public LocalInfo GetLocalInfo()
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return JsonUtility.FromJson<LocalInfo>(BalancyErolabs_Locale());
#else
            var culture = CultureInfo.CurrentCulture;
            return new LocalInfo
            {
                language = culture.TwoLetterISOLanguageName,
                region = culture.IsNeutralCulture || culture.Equals(CultureInfo.InvariantCulture)
                    ? "" : new RegionInfo(culture.Name).TwoLetterISORegionName
            };
#endif
        }

        private static Responses.AuthResponseData Failure(string message) =>
            new Responses.AuthResponseData { ErrorCode = -1, ErrorMessage = message };

        private static bool TryParseGameId(string gameId, out int id) =>
            int.TryParse(gameId, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

        private bool Begin(string gameId, Action<Responses.AuthResponseData> callback)
        {
            string error = null;
            if (_busy || _payments.InProgress) error = "erolabs_busy";
            else if (!TryParseGameId(gameId, out _)) error = "erolabs_game_id_required";
            else if (Controller.Config?.BalancyPlatform != Constants.BalancyPlatform.Erolabs)
                error = "erolabs_platform_required";

            if (error != null)
            {
                callback?.Invoke(Failure(error));
                return false;
            }
            _busy = true;
            return true;
        }

        // Runs an SDK call, initializing the SDK first unless the game has already done it.
        private async Task<SdkResult<SdkUserProfile>> Request(string gameId, Func<ISdkManager, Task<SdkResult<SdkUserProfile>>> call)
        {
            SdkResult<SdkUserProfile> result;
            try
            {
                var sdk = SdkManager.Instance;
                var ready = SdkResult.Success();
                if (!sdk.IsInitialized)
                {
                    TryParseGameId(gameId, out var id);
                    ready = await sdk.InitializeAsync(new SdkOptions { GameId = id });
                }
                if (ready.IsSuccess)
                {
                    sdk.UserStateChanged -= OnUserStateChanged;
                    sdk.UserStateChanged += OnUserStateChanged;
                    result = await call(sdk);
                }
                else result = SdkResult<SdkUserProfile>.Failure(ready.ErrorCode, ready.Message, ready.Exception);
            }
            catch (Exception e)
            {
                result = SdkResult<SdkUserProfile>.Failure(ErrorCode.Unknown, e.Message, e);
            }
            if (!result.IsSuccess) Debug.LogWarning($"EroLabs request failed: {result.ErrorCode} {result.Message}");
            return result;
        }

        // The player can also top up, bind or log out in the page behind the SDK's floating button.
        private void OnUserStateChanged(SdkUserStateChangedEventArgs args)
        {
            if (args.Reason == SdkUserStateChangeReason.Logout || args.Reason == SdkUserStateChangeReason.SessionExpired)
            {
                _profile = null;
                return;
            }
            // A pending call applies its own result.
            if (_busy || _profile == null || !args.HasUserProfile) return;
            _profile = args.UserProfile;
            // Binding gives a guest a new user ID. The next login links it to the current Balancy player.
            if (args.Reason == SdkUserStateChangeReason.AccountBound && args.UserProfile.UserId != _authenticatedId)
                _authenticatedId = null;
        }

        private static Task<Responses.AuthResponseData> SignIn(string userId, string token)
        {
            var done = new TaskCompletionSource<Responses.AuthResponseData>();
            API.Auth.WithErolabs(userId, token, response => done.TrySetResult(response));
            return done.Task;
        }

        private static Task<Responses.ResponseData> SignOut()
        {
            var done = new TaskCompletionSource<Responses.ResponseData>();
            API.Auth.SignOut(response => done.TrySetResult(response));
            return done.Task;
        }

        private async Task<Responses.AuthResponseData> Authenticate(SdkUserProfile profile)
        {
            // The exchange token carries both the access token and the EroLabs device ID,
            // so the server can read the profile and charge coins with it.
            var token = SdkManager.Instance.GetUserExchangeToken();
            if (string.IsNullOrEmpty(profile.UserId) || !token.IsSuccess || string.IsNullOrEmpty(token.Value))
                return Failure("erolabs_profile_unavailable");

            var response = await SignIn(profile.UserId, token.Value);
            if (response.Success)
            {
                _profile = profile;
                _authenticatedId = profile.UserId;
                _token = token.Value;
            }
            return response;
        }

        // The SDK renews its token while the game runs, but the server charges with the one from the last sign-in.
        internal async Task<bool> RefreshSession()
        {
            if (AuthenticatedId == null) return false;
            var token = SdkManager.Instance.GetUserExchangeToken();
            return token.IsSuccess && (token.Value == _token || (await Authenticate(_profile.Value)).Success);
        }

        public async void Login(string gameId, Action<Responses.AuthResponseData> onResult)
        {
            if (!Begin(gameId, onResult)) return;
            Initialize();
            _profile = null;

            var login = await Request(gameId, sdk => sdk.LoginAsync());
            var response = Failure("erolabs_profile_unavailable");
            if (login.IsSuccess)
            {
                // The server links an unknown EroLabs user to the current Balancy player.
                // After an account switch that player belongs to somebody else.
                if (_authenticatedId != null && _authenticatedId != login.Value.UserId)
                {
                    _authenticatedId = null;
                    await SignOut();
                }
                response = await Authenticate(login.Value);
                if (response.Success) await LinkGameAccount(gameId);
            }
            _busy = false;
            onResult?.Invoke(response);
        }

        private async Task LinkGameAccount(string gameId)
        {
            var accountId = GameAccountID;
            if (IsGuest())
            {
                // Binding a guest opens a page, so only prepare the ID for BindGuest and the floating button.
                SdkManager.Instance.SetGameAccountId(accountId);
                return;
            }

            if (!_profile.Value.IsGameAccountLinked)
            {
                var bound = await Request(gameId, sdk => sdk.BindAccountAsync(accountId));
                if (!bound.IsSuccess) return;
                _profile = bound.Value;
            }
            GameAccountID = _profile.Value.IsGameAccountLinked ? _profile.Value.GameAccountId : accountId;
        }

        public async void ReloadProfile(string gameId, Action<SdkUserProfile?> onResult)
        {
            if (!Begin(gameId, _ => onResult?.Invoke(null))) return;
            var info = await Request(gameId, sdk => sdk.GetUserInfoAsync());
            if (info.IsSuccess) _profile = info.Value;
            _busy = false;
            onResult?.Invoke(info.IsSuccess ? info.Value : (SdkUserProfile?)null);
        }

        public async void BindGuest(string gameId, Action<Responses.AuthResponseData> onResult)
        {
            if (AuthenticatedId == null || !IsGuest())
            {
                onResult?.Invoke(Failure("erolabs_guest_required"));
                return;
            }
            if (!Begin(gameId, onResult)) return;

            var accountId = GameAccountID;
            var bound = await Request(gameId, sdk => sdk.BindAccountAsync(accountId));
            var response = Failure("erolabs_guest_not_bound");
            if (bound.IsSuccess && !bound.Value.Guest)
            {
                // The guest no longer exists, even if the Balancy sign-in below fails.
                _profile = bound.Value;
                _authenticatedId = null;
                response = await Authenticate(bound.Value);
                if (response.Success)
                    GameAccountID = bound.Value.IsGameAccountLinked ? bound.Value.GameAccountId : accountId;
            }
            _busy = false;
            onResult?.Invoke(response);
        }

        public void BuyCoins()
        {
            if (AuthenticatedId != null) _ = SdkManager.Instance.OpenTopUpPageAsync();
        }

        public async void Logout(Action<Responses.ResponseData> onResult)
        {
            var loggedOut = _authenticatedId == null && _profile == null;
            if (_busy || _payments.InProgress || loggedOut)
            {
                onResult?.Invoke(Failure(loggedOut ? "erolabs_login_required" : "erolabs_busy"));
                return;
            }
            _busy = true;

            Responses.ResponseData response;
            try
            {
                var logout = await SdkManager.Instance.LogoutAsync();
                response = logout.IsSuccess ? null : Failure(logout.Message ?? "erolabs_logout_failed");
            }
            catch (Exception e)
            {
                response = Failure(e.Message);
            }
            if (response == null)
            {
                _profile = null;
                _authenticatedId = null;
                _token = null;
                response = await SignOut();
            }
            _busy = false;
            onResult?.Invoke(response);
        }
    }
}
