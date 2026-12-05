using System;

namespace PeakCompanion.UI
{
    /// <summary>
    /// 中英双语本地化系统：
    /// - 默认 auto 模式自动同步《PEAK》游戏语言（LocalizedText.CURRENT_LANGUAGE）；
    /// - 亦支持在 Alt+C 伴侣手册中一键手动切换 中文 / English。
    /// </summary>
    public static class Loc
    {
        private static string _overrideMode = "auto"; // "auto" | "zh" | "en"
        private static string _companionName = string.Empty;

        public static string CompanionName
        {
            get => _companionName;
            set => _companionName = (value ?? string.Empty).Trim();
        }

        public static string Name => !string.IsNullOrWhiteSpace(_companionName)
            ? _companionName
            : T("小伴", "Companion");

        public static string NameUpper => Name.ToUpperInvariant();

        public static string Mode
        {
            get => _overrideMode;
            set
            {
                string norm = (value ?? "auto").Trim().ToLowerInvariant();
                if (norm != "zh" && norm != "en") norm = "auto";
                _overrideMode = norm;
            }
        }

        public static bool IsChinese
        {
            get
            {
                if (_overrideMode == "zh") return true;
                if (_overrideMode == "en") return false;
                return DetectGameLanguageIsChinese();
            }
        }

        public static string T(string zh, string en)
        {
            return IsChinese ? zh : en;
        }

        public static string F(string zhFmt, string enFmt, params object[] args)
        {
            string fmt = IsChinese ? zhFmt : enFmt;
            try
            {
                return string.Format(fmt, args);
            }
            catch
            {
                return fmt;
            }
        }

        private static bool DetectGameLanguageIsChinese()
        {
            try
            {
                LocalizedText.Language lang = LocalizedText.CURRENT_LANGUAGE;
                return lang == LocalizedText.Language.SimplifiedChinese ||
                       lang == LocalizedText.Language.TraditionalChinese;
            }
            catch
            {
                return true;
            }
        }
    }
}
