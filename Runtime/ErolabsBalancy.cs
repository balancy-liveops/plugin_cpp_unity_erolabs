using System;
using System.Collections;
using System.Globalization;
using Balancy.Core;
using Balancy.Payments;
using Erolabs.Sdk.Unity;
using Games.Coresdk.Unity;
using UnityEngine;
#if UNITY_WEBGL && !UNITY_EDITOR
using System.Runtime.InteropServices;
using Newtonsoft.Json;
using UnityEngine.Networking;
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
        private readonly ErolabsRunner _runner;
        private readonly ErolabsPurchaseSystem _payments;
        private ProfileResult.user_info _profile;
        private string _authenticatedId;
        private bool _busy;
#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] private static extern string BalancyErolabs_Token();
        [DllImport("__Internal")] private static extern string BalancyErolabs_Locale();
        private const string WebOrigin = "https://paaypi.ebuajk.com";
        private string _webToken;

        // A browser host may provide its own account binding UI and return the new launch token.
        public Action<string, string, Action<string>> OpenWebBinding { get; set; }
#else
        private bool _initialized;
#endif

        public static ErolabsNetwork ErolabsInstance
        {
            get
            {
                if (_instance == null || _instance._runner == null)
                    _instance = new ErolabsNetwork();
                return _instance;
            }
        }

        private ErolabsNetwork()
        {
            var host = new GameObject("BalancyErolabs");
            UnityEngine.Object.DontDestroyOnLoad(host);
            _runner = host.AddComponent<ErolabsRunner>();
            _payments = new ErolabsPurchaseSystem(this);
        }

        // Register from Start, after Unity IAP's RuntimeInitializeOnLoadMethod.
        public void Initialize() => BalancyPaymentManager.SetPaymentSystem(_payments);

        public ProfileResult.user_info GetUserInfo() => _profile;
        public bool IsGuest() => string.IsNullOrEmpty(_profile?.account);

        internal string AuthenticatedId =>
            !_busy && _profile?.user_id == _authenticatedId ? _authenticatedId : null;

        public string GameAccountID
        {
            get
            {
                if (_profile == null) return null;
                var customId = Profiles.System?.GeneralInfo?.CustomId;
                return IsGuest() || string.IsNullOrEmpty(customId) ? _profile.user_id : customId;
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

        private bool Begin(string gameId, Action<Responses.AuthResponseData> callback)
        {
            string error = null;
            if (_busy || _payments.InProgress) error = "erolabs_busy";
            else if (string.IsNullOrEmpty(gameId)) error = "erolabs_game_id_required";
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

        public void Login(string gameId, Action<Responses.AuthResponseData> onResult)
        {
            if (!Begin(gameId, onResult)) return;
            Initialize();
            _authenticatedId = null;
            _profile = null;
            LoadProfile(gameId, (profile, token) => Authenticate(gameId, profile, token, null, onResult));
        }

        public void ReloadProfile(string gameId, Action<ProfileResult.user_info> onResult)
        {
            if (!Begin(gameId, _ => onResult?.Invoke(null))) return;
            LoadProfile(gameId, (profile, token) =>
            {
                if (string.IsNullOrEmpty(profile?.user_id) || string.IsNullOrEmpty(token))
                    profile = null;
                if (profile?.user_id != _authenticatedId) _authenticatedId = null;
                _profile = profile;
                _busy = false;
                onResult?.Invoke(profile);
            });
        }

        private void LoadProfile(string gameId, Action<ProfileResult.user_info, string> done)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            if (string.IsNullOrEmpty(_webToken)) _webToken = BalancyErolabs_Token();
            _runner.StartCoroutine(WebProfile(_webToken, done));
#else
            _runner.StartCoroutine(NativeProfile(gameId, done));
#endif
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        private static IEnumerator WebProfile(string token, Action<ProfileResult.user_info, string> done)
        {
            ProfileResult.user_info profile = null;
            if (!string.IsNullOrEmpty(token))
            {
                using var request = UnityWebRequest.Get(WebOrigin + "/api/getUserInfo");
                request.timeout = 20;
                request.SetRequestHeader("Authorization", token);
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success)
                {
                    try { profile = JsonConvert.DeserializeObject<ProfileResult.ProfileData>(request.downloadHandler.text)?.user_info; }
                    catch (JsonException) { Debug.LogWarning("Invalid EroLabs profile response"); }
                }
            }
            done(profile, token);
        }

        private static IEnumerator WebBind(string gameId, string accountId, string token, Action<bool> done)
        {
            var form = new WWWForm();
            form.AddField("game_id", gameId);
            form.AddField("game_account", accountId);
            form.AddField("platform", Platform.R18.ToString());
            using var request = UnityWebRequest.Post(WebOrigin + "/api/accountBindGame", form);
            request.timeout = 20;
            request.SetRequestHeader("Authorization", token);
            yield return request.SendWebRequest();
            bool success = false;
            if (request.result == UnityWebRequest.Result.Success)
            {
                try { success = JsonConvert.DeserializeObject<ProfileResult.ProfileData>(request.downloadHandler.text)?.result == "0000"; }
                catch (JsonException) { Debug.LogWarning("Invalid EroLabs binding response"); }
            }
            done(success);
        }
#else
        private IEnumerator NativeProfile(string gameId, Action<ProfileResult.user_info, string> done)
        {
            if (!_initialized)
                yield return ErolabsSDK.Initialize(ok => _initialized = ok);
            if (!_initialized)
            {
                done(null, null);
                yield break;
            }
            ErolabsSDK.OpenLogin(gameId, result =>
                done(result?.IsSuccess == true ? result.Data?.user_info : null, ErolabsSDK.Token));
        }
#endif

        private void Authenticate(string gameId, ProfileResult.user_info profile, string token,
            string guestAccount, Action<Responses.AuthResponseData> callback)
        {
            void Finish(Responses.AuthResponseData response)
            {
                _busy = false;
                callback?.Invoke(response);
            }

            if (string.IsNullOrEmpty(profile?.user_id) || string.IsNullOrEmpty(token) ||
                (guestAccount != null && string.IsNullOrEmpty(profile.account)))
            {
                Finish(Failure(guestAccount == null ? "erolabs_profile_unavailable" : "erolabs_guest_not_bound"));
                return;
            }

            API.Auth.WithErolabs(profile.user_id, token, result =>
            {
                if (!result.Success)
                {
                    Finish(result);
                    return;
                }
                _profile = profile;
                _authenticatedId = profile.user_id;
#if UNITY_WEBGL && !UNITY_EDITOR
                _webToken = token;
#endif
                if (guestAccount != null)
                {
                    GameAccountID = guestAccount;
                    Finish(result);
                    return;
                }

                var accountId = GameAccountID;
                void Bound(bool success)
                {
                    if (success) GameAccountID = accountId;
                    else Debug.LogWarning("EroLabs account binding not confirmed. The account may already be linked.");
                    Finish(result);
                }
#if UNITY_WEBGL && !UNITY_EDITOR
                _runner.StartCoroutine(WebBind(gameId, accountId, token, Bound));
#else
                ErolabsSDK.PostAccountBindGame(gameId, accountId, binding => Bound(binding?.IsSuccess == true));
#endif
            });
        }

        public void BindGuest(string gameId, Action<Responses.AuthResponseData> onResult)
        {
            if (AuthenticatedId == null || !IsGuest())
            {
                onResult?.Invoke(Failure("erolabs_guest_required"));
                return;
            }
            if (!Begin(gameId, onResult)) return;
            var accountId = GameAccountID;
            void Complete(ProfileResult.user_info profile, string token) =>
                Authenticate(gameId, profile, token, accountId, onResult);
#if UNITY_WEBGL && !UNITY_EDITOR
            if (OpenWebBinding == null)
            {
                // A portal may already have completed registration in another tab.
                _runner.StartCoroutine(WebProfile(_webToken, Complete));
                return;
            }

            bool handled = false;
            void OnWebBound(string token)
            {
                if (handled) return;
                handled = true;
                _runner.StartCoroutine(WebProfile(token, Complete));
            }
            try { OpenWebBinding(gameId, accountId, OnWebBound); }
            catch (Exception) { OnWebBound(null); }
#else
            ErolabsSDK.OpenAccountBindGame(gameId, accountId, result =>
                Complete(result?.IsSuccess == true ? result.Data?.user_info : null, ErolabsSDK.Token));
#endif
        }

        public void BuyCoins()
        {
            if (AuthenticatedId == null) return;
#if UNITY_WEBGL && !UNITY_EDITOR
            Application.OpenURL(WebOrigin + "/payment?jwt=" + Uri.EscapeDataString(_webToken) +
                "&lang=" + Uri.EscapeDataString(GetLocalInfo().Language));
#else
            ErolabsSDK.OpenPayment();
#endif
        }

        public void Logout(Action<Responses.ResponseData> onResult)
        {
            if (_busy || _payments.InProgress || _authenticatedId == null)
            {
                onResult?.Invoke(Failure(_authenticatedId == null ? "erolabs_login_required" : "erolabs_busy"));
                return;
            }
            _busy = true;
            void SignOut()
            {
                _profile = null;
                _authenticatedId = null;
                API.Auth.SignOut(result =>
                {
                    _busy = false;
                    onResult?.Invoke(result);
                });
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            _webToken = null;
            SignOut();
#else
            ErolabsSDK.OpenLogout(result =>
            {
                if (result != null && result.Exception == null) SignOut();
                else
                {
                    _busy = false;
                    onResult?.Invoke(Failure(result?.Exception?.Message ?? "erolabs_logout_failed"));
                }
            });
#endif
        }
    }
}
