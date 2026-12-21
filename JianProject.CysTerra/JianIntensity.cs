using System;
using System.Globalization;
using System.Text;
using static Cryville.EEW.TagTypeKeys;
using Cryville.EEW;

namespace JianProject.CysTerra {
	/// <summary>
	/// Maps agency id to the CysTerra intensity subtype used for list colors and feature tags.
	/// </summary>
	public static class JianIntensity {
		public static TagTypeKey KeyForAgency(string agency) {
			var a = agency.ToLowerInvariant();
			if (a.StartsWith("jma", StringComparison.Ordinal)) {
				return IntensityJMA;
			}
			if (a.StartsWith("cwa", StringComparison.Ordinal)) {
				return IntensityCWASIS;
			}
			if (a.Contains("cenc") || a.StartsWith("cea", StringComparison.Ordinal) || a.StartsWith("beijing", StringComparison.Ordinal)) {
				return IntensityCSIS;
			}
			if (a is "usgs" or "sa" || a.StartsWith("sa", StringComparison.Ordinal)) {
				return IntensityMMI;
			}
			return Intensity;
		}

		/// <summary>
		/// 写入 <c>Intensity:JMA</c> / Severity 的值。JMA 只接受 <c>1</c>…<c>7</c> / <c>5-</c> / <c>5+</c> 等，
		/// 上游常见的 <c>5強</c> 必须先规范化，否则 TaggedProperties 会 FormatException 崩掉。
		/// </summary>
		public static object RawValue(TagTypeKey key, string intensity) {
			if (Equals(key, IntensityJMA)) {
				return NormalizeJma(intensity) ?? intensity;
			}
			if (Equals(key, IntensityCSIS) || Equals(key, IntensityMMI)) {
				if (double.TryParse(intensity, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) {
					return n;
				}
			}
			return intensity;
		}

		/// <summary>
		/// 为 JMA 选可用的 tag：能规范成枚举则用 <see cref="IntensityJMA"/>，否则退回通用 Intensity，避免崩溃。
		/// </summary>
		public static TagTypeKey KeyForValue(string agency, string intensity, out object raw) {
			var key = KeyForAgency(agency);
			if (Equals(key, IntensityJMA)) {
				var n = NormalizeJma(intensity);
				if (n != null) {
					raw = n;
					return IntensityJMA;
				}
				raw = intensity;
				return Intensity;
			}
			raw = RawValue(key, intensity);
			return key;
		}

		/// <summary>
		/// <c>5強</c>/<c>５弱</c>/<c>震度6強</c> → <c>5+</c>/<c>5-</c>/<c>6+</c>；已是 <c>5+</c> 则原样。
		/// 无法识别时返回 null。
		/// </summary>
		public static string? NormalizeJma(string? intensity) {
			if (string.IsNullOrWhiteSpace(intensity)) {
				return null;
			}

			var sb = new StringBuilder(intensity.Trim().Length);
			foreach (var ch in intensity.Trim()) {
				sb.Append(ch switch {
					'０' => '0',
					'１' => '1',
					'２' => '2',
					'３' => '3',
					'４' => '4',
					'５' => '5',
					'６' => '6',
					'７' => '7',
					'８' => '8',
					'９' => '9',
					'＋' => '+',
					'－' or '—' or '–' => '-',
					_ => ch,
				});
			}
			var s = sb.ToString();
			s = s.Replace("震度", "", StringComparison.Ordinal)
				.Replace("最大", "", StringComparison.Ordinal)
				.Replace(" ", "", StringComparison.Ordinal)
				.Replace("\u3000", "", StringComparison.Ordinal)
				.Trim();

			if (s.Length == 0 || s is "-" or "—" or "不明" or "調査中" or "调查中" or "未" or "なし") {
				return null;
			}

			// 5強 / 5强 / 6弱 → 5+ / 6-
			s = s.Replace("強", "+", StringComparison.Ordinal)
				.Replace("强", "+", StringComparison.Ordinal)
				.Replace("弱", "-", StringComparison.Ordinal);

			if (s.Length >= 1 && s[0] == '#') {
				s = s.Substring(1);
			}

			if (s.Length == 1 && s[0] is >= '1' and <= '7') {
				return s;
			}
			if (s.Length == 2
				&& s[0] is >= '1' and <= '7'
				&& (s[1] is '+' or '-')) {
				// JMA 细分仅 5± / 6±
				if (s[0] is '5' or '6') {
					return s;
				}
				return s[0].ToString();
			}

			return null;
		}
	}
}
