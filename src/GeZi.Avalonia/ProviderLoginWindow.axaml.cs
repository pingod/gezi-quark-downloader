// GeZi —— 夸克网盘下载器 (Quark netdisk downloader)
// Copyright (C) 2026  Yi Yuan
// GPL-3.0-or-later — 详见仓库根目录 LICENSE

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using GeZi.Providers.Cloud;
using GeZi.Providers.Xunlei;

namespace GeZi.Avalonia
{
    /// <summary>
    /// 非夸克网盘的凭据登录窗口（UC / 阿里 / 迅雷）。
    ///
    /// Linux 没有 WebView2，上游 WPF 那条「内嵌浏览器抓令牌」的路走不通；
    /// 这里保留同一条校验链路（provider.GetAccountAsync），只把获取方式换成粘贴。
    /// 校验成功后把 provider 回写的完整字段落到账号档案，令牌轮换不会丢。
    /// </summary>
    public partial class ProviderLoginWindow : Window
    {
        private sealed class Choice
        {
            public CloudPlatform Platform { get; set; }
            public override string ToString() => Platform?.Label ?? "";
        }

        private ComboBox _platformBox;
        private TextBox _credentialBox;
        private TextBlock _hint;
        private TextBlock _status;
        private Button _loginBtn;

        /// <summary>校验并保存成功后的账号；取消/失败为 null。</summary>
        public AccountProfile Result { get; private set; }

        public ProviderLoginWindow()
        {
            AvaloniaXamlLoader.Load(this);

            _platformBox = this.FindControl<ComboBox>("PlatformBox");
            _credentialBox = this.FindControl<TextBox>("CredentialBox");
            _hint = this.FindControl<TextBlock>("Hint");
            _status = this.FindControl<TextBlock>("Status");
            _loginBtn = this.FindControl<Button>("LoginBtn");

            _platformBox.ItemsSource = new[]
            {
                new Choice { Platform = CloudPlatform.Uc },
                new Choice { Platform = CloudPlatform.Aliyun },
                new Choice { Platform = CloudPlatform.Xunlei },
            };
            _platformBox.SelectedIndex = 0;
            _platformBox.SelectionChanged += (s, e) => UpdateHint();
            UpdateHint();
        }

        private CloudPlatform Selected =>
            (_platformBox.SelectedItem as Choice)?.Platform ?? CloudPlatform.Uc;

        private void UpdateHint()
        {
            switch (Selected.Key)
            {
                case "uc":
                    _hint.Text = "浏览器登录 drive.uc.cn 后，复制请求头里的整串 Cookie"
                        + "（至少含 __pus / __puus）。";
                    break;
                case "aliyun":
                    _hint.Text = "粘贴 refresh_token（可带 rt: 前缀）。"
                        + "只有 access_token 时加 at: 前缀 —— 那种约 2 小时后需要重新登录。";
                    break;
                case "xunlei":
                    _hint.Text = "粘贴 refresh_token（可带 xlrt: 前缀），"
                        + "或网页登录得到的 xlrec: 记录（含设备号，最稳）。";
                    break;
            }
            _status.Text = "";
        }

        private async void OnLoginClick(object sender, RoutedEventArgs e)
        {
            string raw = (_credentialBox.Text ?? "").Trim();
            if (raw.Length == 0)
            {
                _status.Text = "请先粘贴凭据。";
                return;
            }

            CloudPlatform platform = Selected;
            Dictionary<string, string> fields;
            string parseError = TryBuildFields(platform, raw, out fields);
            if (parseError != null)
            {
                _status.Text = parseError;
                return;
            }

            _loginBtn.IsEnabled = false;
            _status.Text = "正在验证 " + platform.Label + "…";
            try
            {
                var provider = CloudProviderRegistry.Get(platform);
                if (provider == null)
                {
                    _status.Text = platform.Label + " 暂不支持。";
                    return;
                }

                var cred = new CloudCredential(platform, "", fields);
                CloudAccount account = await provider.GetAccountAsync(cred);

                // provider 可能在验证过程中轮换 refresh_token / 生成 deviceId，
                // 以它回写的快照为准，否则下一次启动会拿旧令牌。
                var snapshot = new Dictionary<string, string>(
                    cred.SnapshotFields(), StringComparer.OrdinalIgnoreCase);

                string nick = account?.Nickname ?? "";
                string key = !string.IsNullOrEmpty(nick)
                    ? nick
                    : platform.Key + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);

                AccountStore.Save(key, nick, platform.Key, snapshot);

                snapshot.TryGetValue(CloudCredential.PrimaryKey, out string primary);
                Result = new AccountProfile
                {
                    Platform = platform.Key,
                    Key = key,
                    Nick = nick,
                    Cookie = primary ?? "",
                    Fields = snapshot,
                    LastUsedUtc = DateTime.UtcNow,
                };

                Close(true);
            }
            catch (CloudApiException ex)
            {
                _status.Text = "验证失败：" + ex.Message;
            }
            catch (Exception ex)
            {
                _status.Text = "验证失败：" + ex.GetType().Name + " " + ex.Message;
            }
            finally
            {
                _loginBtn.IsEnabled = true;
            }
        }

        /// <summary>
        /// 把粘贴文本翻译成 CloudCredential 字段。
        /// 返回 null 表示成功；否则是给用户看的原因。
        /// </summary>
        private static string TryBuildFields(CloudPlatform platform, string raw,
            out Dictionary<string, string> fields)
        {
            fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (platform == CloudPlatform.Uc)
            {
                if (raw.IndexOf("__pus", StringComparison.Ordinal) < 0
                    && raw.IndexOf("__puus", StringComparison.Ordinal) < 0)
                    return "这不像 UC Cookie：至少要有 __pus 或 __puus。";
                fields[CloudCredential.PrimaryKey] = raw;
                return null;
            }

            if (platform == CloudPlatform.Aliyun)
            {
                if (raw.StartsWith("at:", StringComparison.Ordinal))
                    fields[CloudCredential.SecondaryKey] = raw.Substring(3).Trim();
                else if (raw.StartsWith("rt:", StringComparison.Ordinal))
                    fields[CloudCredential.PrimaryKey] = raw.Substring(3).Trim();
                else
                    fields[CloudCredential.PrimaryKey] = raw;
                return null;
            }

            // 迅雷：xlrec: 打包记录优先（refresh_token + 设备号一起用才不会被判验证码）
            string at = "", rt = "", dev = "", cap = "", sub;
            if (XunleiProtocol.TryParseRecord(raw, out at, out rt, out sub, out dev, out cap))
            {
                fields["accessToken"] = at;
                fields["refreshToken"] = rt;
                if (!string.IsNullOrEmpty(dev)) fields["deviceId"] = dev;
                if (!string.IsNullOrEmpty(cap)) fields["captchaToken"] = cap;
                fields[CloudCredential.PrimaryKey] =
                    !string.IsNullOrEmpty(rt) ? rt : at;
                return null;
            }

            if (raw.StartsWith("xlrt:", StringComparison.Ordinal))
                raw = raw.Substring(5).Trim();

            if (raw.Length == 0)
                return "迅雷令牌为空。";

            fields["refreshToken"] = raw;
            fields[CloudCredential.PrimaryKey] = raw;
            return null;
        }

        private void OnCancelClick(object sender, RoutedEventArgs e) => Close(false);
    }
}
