using System;
using System.Text;

namespace Cocoar.SignalARRR.Common.Constants {
    public static class ClientInstanceHandshake {
        public const string InstanceParameter = "signalarrr-instance";
        public const string FeaturesParameter = "signalarrr-features";
        public const string DurableCallsFeature = "durable-1";

        /// <summary>The maximum UTF-8 length of an instance identifier accepted by the server.</summary>
        public const int MaxInstanceIdBytes = 256;

        public static bool IsValidInstanceId(string? instanceId) =>
            !string.IsNullOrWhiteSpace(instanceId)
            && instanceId!.IndexOf('\0') < 0
            && Encoding.UTF8.GetByteCount(instanceId) <= MaxInstanceIdBytes;

        public static Uri AddToUrl(Uri url, string instanceId) {
            if (!IsValidInstanceId(instanceId)) {
                throw new ArgumentException($"A client instance identifier must be nonempty and fit in {MaxInstanceIdBytes} UTF-8 bytes.", nameof(instanceId));
            }
            var builder = new UriBuilder(url);
            var query = builder.Query.TrimStart('?');
            var parameters = query.Split('&');
            var retained = Array.FindAll(parameters, parameter => {
                var name = Uri.UnescapeDataString(parameter.Split('=')[0]);
                return name.Length > 0
                    && !string.Equals(name, InstanceParameter, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(name, FeaturesParameter, StringComparison.OrdinalIgnoreCase);
            });
            var prefix = retained.Length == 0 ? "" : string.Join("&", retained) + "&";
            builder.Query = prefix + InstanceParameter + "=" + Uri.EscapeDataString(instanceId)
                + "&" + FeaturesParameter + "=" + DurableCallsFeature;
            return builder.Uri;
        }
    }
}
