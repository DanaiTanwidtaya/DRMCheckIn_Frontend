using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DRMCheckIn.Models;

namespace DRMCheckIn.Services
{
    public class DRMService(
        IHttpClientFactory httpClientFactory,
        ILogger<DRMService> logger)
    {
        private readonly HttpClient _httpClient =
            httpClientFactory.CreateClient("DRMApi");

        private readonly IHttpClientFactory _httpClientFactory = httpClientFactory;

        private readonly ILogger<DRMService> _logger = logger;

        private readonly JsonSerializerOptions _jsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        // GET
        private async Task<T?> GetAsync<T>(string endpoint)
        {
            try
            {
                var response = await _httpClient.GetAsync(endpoint);

                response.EnsureSuccessStatusCode();

                return await response.Content
                    .ReadFromJsonAsync<T>(_jsonOptions);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error fetching data from {Endpoint}",
                    endpoint);

                throw;
            }
        }

        private async Task<string> GetStringAsync(string endpoint)
        {
            try
            {
                var response = await _httpClient.GetAsync(endpoint);

                var content = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError(
                        "CRM API returned error. Endpoint: {Endpoint}, StatusCode: {StatusCode}, Response: {Response}",
                        endpoint,
                        (int)response.StatusCode,
                        content);

                    response.EnsureSuccessStatusCode();
                }

                return content;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error fetching data from {Endpoint}",
                    endpoint);

                throw;
            }
        }

        // POST ส่ง body แบบ JSON แล้วอ่านผลลัพธ์กลับมาเป็น string
        private async Task<string> PostStringAsync<T>(string endpoint, T data)
        {
            try
            {
                var response = await _httpClient.PostAsJsonAsync(
                    endpoint,
                    data,
                    _jsonOptions);

                response.EnsureSuccessStatusCode();

                return await response.Content.ReadAsStringAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error posting data to {Endpoint}",
                    endpoint);

                throw;
            }
        }

        private async Task<HttpResponseMessage> PostAsync<T>(string endpoint, T data)
        {
            var startTime = DateTime.Now;

            try
            {

                var response = await _httpClient.PostAsJsonAsync(
                    endpoint,
                    data,
                    _jsonOptions);

                var elapsed = DateTime.Now - startTime;

                return response;
            }
            catch (Exception ex)
            {
                var elapsed = DateTime.Now - startTime;

                _logger.LogError(
                    ex,
                    "========== PostAsync ERROR ==========\n" +
                    "Endpoint: {Endpoint}\n" +
                    "Data Type: {DataType}\n" +
                    "Elapsed: {ElapsedSeconds:F2} seconds\n" +
                    "Exception Type: {ExceptionType}\n" +
                    "Message: {Message}",
                    endpoint,
                    typeof(T).FullName,
                    elapsed.TotalSeconds,
                    ex.GetType().FullName,
                    ex.Message);

                throw;
            }
        }

        // PUT
        private async Task<HttpResponseMessage> PutAsync<T>(string endpoint, T data)
        {
            try
            {
                return await _httpClient.PutAsJsonAsync(
                    endpoint,
                    data,
                    _jsonOptions);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error putting data to {Endpoint}",
                    endpoint);

                throw;
            }
        }

        private static long ExtractFileId(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var propName in new[] { "Id", "id", "file_id", "fileId", "FileId" })
                    {
                        if (element.TryGetProperty(propName, out var idProp))
                        {
                            if (idProp.ValueKind == JsonValueKind.Number &&
                                idProp.TryGetInt64(out var numId) && numId > 0)
                            {
                                return numId;
                            }
                            if (idProp.ValueKind == JsonValueKind.String &&
                                long.TryParse(idProp.GetString(), out var parsedId) && parsedId > 0)
                            {
                                return parsedId;
                            }
                        }
                    }

                    // ค้นหาในตัวห่อที่พบบ่อย
                    foreach (var wrapper in new[] { "data", "Data", "result", "Result", "response", "Response" })
                    {
                        if (element.TryGetProperty(wrapper, out var wrapped))
                        {
                            var found = ExtractFileId(wrapped);
                            if (found > 0) return found;
                        }
                    }
                    return 0;

                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray())
                    {
                        var found = ExtractFileId(item);
                        if (found > 0) return found;
                    }
                    return 0;

                case JsonValueKind.Number:
                    return element.TryGetInt64(out var directId) ? directId : 0;

                case JsonValueKind.String:
                    return long.TryParse(element.GetString(), out var directParsed) ? directParsed : 0;

                default:
                    return 0;
            }
        }

        public async Task<(bool Success, int StatusCode, long FileId, string Response)> PostFile(PostFile request)
        {
            try
            {
                var response = await PostAsync(
                    "postFile",
                    request);

                string json =
                    await response.Content.ReadAsStringAsync();

                _logger.LogInformation(
                    "PostFile response: StatusCode={StatusCode}, Body={Body}",
                    (int)response.StatusCode,
                    json);

                long fileId = 0;

                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        using var doc =
                            JsonDocument.Parse(json);

                        fileId = ExtractFileId(doc.RootElement);
                    }
                    catch
                    {
                        // Ignore invalid ID response
                    }
                }

                return (
                    response.IsSuccessStatusCode,
                    (int)response.StatusCode,
                    fileId,
                    json
                );
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error posting file");

                throw;
            }
        }

        public async Task<string> GetFile(long id)
        {
            try
            {
                return await GetStringAsync(
                    $"getFile?Id={id}")
                    ?? "[]";
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error getting file {Id}",
                    id);

                throw;
            }
        }

        public async Task<(int StatusCode, string Body)> PostPlanDetail(object request)
        {
            var response = await PostAsync("PostPlanDetail", request);
            var body = await response.Content.ReadAsStringAsync();
            return ((int)response.StatusCode, body);
        }

        public async Task<string> GetPlanDetail(string uuid)
        {
            return await GetStringAsync($"GetPlanDetail?uuid={Uri.EscapeDataString(uuid)}");
        }

        public async Task<(int StatusCode, string Body)> UploadDmsFile(UploadDmsFileRequest request)
        {
            var response = await PostAsync("uploadDmsFile", request);
            var body = await response.Content.ReadAsStringAsync();
            return ((int)response.StatusCode, body);
        }

        public async Task<(int StatusCode, byte[] Bytes, string? ContentType)> GetDmsFile(string type, string docFileId)
        {
            var response = await _httpClient.GetAsync(
                $"getDmsFile?type={Uri.EscapeDataString(type)}&docFileId={Uri.EscapeDataString(docFileId)}");
            var bytes = await response.Content.ReadAsByteArrayAsync();
            return ((int)response.StatusCode, bytes, response.Content.Headers.ContentType?.MediaType);
        }

        public async Task<(bool Success, int StatusCode, string Response)> DeleteFile(long id)
        {
            try
            {

                var request = new
                {
                    Id = id
                };

                var response = await PutAsync(
                    "deleteFile",
                    request);

                var body = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError(
                        "deleteFile failed. Id={Id}, StatusCode={StatusCode}, Body={Body}",
                        id,
                        (int)response.StatusCode,
                        body);
                }

                return (
                    response.IsSuccessStatusCode,
                    (int)response.StatusCode,
                    body);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Error updating file {Id}",
                    id);

                throw;
            }
        }

    }
}
