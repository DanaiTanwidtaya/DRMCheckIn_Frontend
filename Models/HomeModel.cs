using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DRMCheckIn.Models
{

    public class PostFile
    {
        [JsonPropertyName("name")]
        public string? name { get; set; }

        [JsonPropertyName("path")]
        public string? path { get; set; }
        
        [JsonPropertyName("created_by")]
        public string? created_by { get; set; }

        [JsonPropertyName("dms_doc_file_id")]
        public string? dms_doc_file_id { get; set; }
    }

    public class UploadDmsFileRequest
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "";

        [JsonPropertyName("traceId")]
        public string TraceId { get; set; } = "";

        [JsonPropertyName("remark")]
        public string? Remark { get; set; }

        [JsonPropertyName("file")]
        public UploadDmsFileItem File { get; set; } = new();
    }

    public class CheckInPhoto
    {
        [JsonPropertyName("data")]
        public string Data { get; set; } = ""; // data URL หรือ base64
    }

    public class CheckInRequest
    {
        [JsonPropertyName("uuid")]
        public string Uuid { get; set; } = "";

        [JsonPropertyName("location")]
        public string? Location { get; set; }

        [JsonPropertyName("checkInDate")]
        public string? CheckInDate { get; set; }

        [JsonPropertyName("selfie")]
        public CheckInPhoto? Selfie { get; set; }

        [JsonPropertyName("tent")]
        public CheckInPhoto? Tent { get; set; }

        [JsonPropertyName("others")]
        public List<CheckInPhoto> Others { get; set; } = new();
    }

    public class UploadDmsFileItem
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("contentType")]
        public string? ContentType { get; set; }

        [JsonPropertyName("data")]
        public string Data { get; set; } = "";
    }

}
