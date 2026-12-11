namespace AssetRipper.Import.Structure.Assembly;

/// <summary>
/// General-purpose classifier for third-party mobile SDK assemblies (advertising, mediation,
/// attribution, analytics, crash reporting, push notifications, IAP/subscription wrappers,
/// social/platform services, and hyper-casual publisher wrappers).
/// Never classifies game assemblies (Assembly-CSharp*, gameplay modules) or core Unity/rendering/UI/plugin libraries as SDKs.
/// </summary>
public static class ThirdPartySdkFilter
{
	private static readonly string[] SdkAssemblyPrefixes =
	[
		// Ads & Mediation
		"MaxSdk",
		"AppLovin",
		"GoogleMobileAds",
		"AdMob",
		"IronSource",
		"LevelPlay",
		"UnityEngine.Advertisements",
		"Unity.Advertisements",
		"Amazon.Scripts",
		"AmazonAds",
		"Amazon.APS",
		"Vungle",
		"Liftoff",
		"Chartboost",
		"AdColony",
		"Tapjoy",
		"Fyber",
		"MoPub",
		"InMobi",
		"Mintegral",
		"Pangle",
		"ByteDance.Union",
		"Yodo1",
		"BidMachine",
		"Moloco",
		"Bigo",
		"TopOn",
		"AnyThink",
		"TradPlus",
		"Smaato",
		"Ogury",
		"StartApp",
		"Meta.AudienceNetwork",
		"AudienceNetwork",
		"PubMatic",
		"HyprMX",
		"DTExchange",
		"DigitalTurbine",
		"Kidoz",
		"SuperAwesome",
		"MyTarget",
		"YandexMobileAds",
		"HuaweiAds",

		// Attribution, Analytics, Crash, Push, Consent & Store Services
		"Adjust",
		"AdjustSdk",
		"AppsFlyer",
		"AppsFlyerSDK",
		"Firebase",
		"Facebook.Unity",
		"Facebook.Wit",
		"Google.Ads",
		"Google.UMP",
		"Google.Play",
		"GooglePlayGames",
		"Google.MiniJson",
		"Google.VersionHandler",
		"Google.ExternalDependencyManager",
		"Google.IOSResolver",
		"Google.JarResolver",
		"SingularSDK",
		"SingularSdk",
		"Singular.Unity",
		"Tenjin",
		"GameAnalytics",
		"Kochava",
		"BranchUnityWrapper",
		"BranchSdk",
		"Branch.SDK",
		"OneSignal",
		"Amplitude",
		"Mixpanel",
		"ThinkingAnalytics",
		"TalkingData",
		"Umeng",
		"Flurry",
		"ByteBrew",
		"Datadog",
		"Sentry",
		"Bugsnag",
		"Backtrace",
		"Embrace",
		"CleverTap",
		"Braze",
		"Airship",
		"Leanplum",
		"Localytics",
		"TapResearch",
		"Pollfish",
		"Usercentrics",
		"OneTrust",
		"Didomi",
		"Unity.Services",
		"UnityEngine.Analytics",
		"Unity.Analytics",
		"Unity.Notifications",
		"Unity.Mobile.AndroidLogcat",

		// IAP / Subscriptions / Billing
		"revenuecat",
		"UnityEngine.Purchasing",
		"Unity.Purchasing",
		"Adapty",
		"Qonversion",
		"Superwall",
		"Xsolla",
		"CodaPay",

		// Publisher Wrapper SDKs
		"HomaGames",
		"HomaBelly",
		"Voodoo",
		"VoodooSauce",
		"LionStudios",
		"LionAnalytics",
		"LionCore",
		"Supersonic",
		"SupersonicWisdom",
		"CrazyLabs",
		"TabTale",
		"CLIK",
		"SayGames",
		"SayKit",
		"Kwalee",
		"AzurGames",
		"TapNation",
		"Rollic",
		"ElephantSdk",
		"Elephant.Core",
		"GoodJobGames",
		"BoomBit",
		"Gismart",
		"MondayOFF",
		"Playgendary",
		"Ketchapp",
		"ZPLAY",
		"YsoCorp",
		"CodaPlatform",
	];

	private static readonly string[] ExtraUserPrefixes = ParseExtraPrefixes();

	private static string[] ParseExtraPrefixes()
	{
		string? env = Environment.GetEnvironmentVariable("ASSETRIPPER_EXTRA_SDK_PREFIXES");
		if (string.IsNullOrWhiteSpace(env))
		{
			return [];
		}

		return env.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
	}

	public static bool IsStrippingEnabledByEnvironment =>
		Environment.GetEnvironmentVariable("ASSETRIPPER_STRIP_SDKS") != "0";

	public static string CleanAssemblyName(string? assemblyName)
	{
		if (string.IsNullOrWhiteSpace(assemblyName))
		{
			return string.Empty;
		}
		string clean = assemblyName.Trim();
		if (clean.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
		{
			clean = clean[..^4];
		}
		return clean;
	}

	public static bool IsSdkAssembly(string? assemblyName)
	{
		string clean = CleanAssemblyName(assemblyName);
		if (clean.Length == 0)
		{
			return false;
		}

		// Never strip predefined game assemblies or core .NET / Unity engine runtime modules.
		if (clean.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
			|| clean.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
			|| clean.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
			|| clean.Equals("System", StringComparison.OrdinalIgnoreCase)
			|| clean.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
			|| clean.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase)
			|| clean.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
			|| clean.Equals("UnityEngine", StringComparison.OrdinalIgnoreCase)
			|| clean.Equals("UnityEngine.UI", StringComparison.OrdinalIgnoreCase)
			|| (clean.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase) && clean.EndsWith("Module", StringComparison.OrdinalIgnoreCase)))
		{
			return false;
		}

		foreach (string prefix in SdkAssemblyPrefixes)
		{
			if (MatchesPrefix(clean, prefix))
			{
				return true;
			}
		}

		foreach (string prefix in ExtraUserPrefixes)
		{
			if (MatchesPrefix(clean, prefix))
			{
				return true;
			}
		}

		return false;
	}

	private static bool MatchesPrefix(string assemblyName, string prefix)
	{
		if (!assemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		if (assemblyName.Length == prefix.Length)
		{
			return true;
		}

		char next = assemblyName[prefix.Length];
		return next is '.' or '_' or '-';
	}
}
