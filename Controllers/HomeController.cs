using DRMCheckIn.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Diagnostics;
using System.Globalization;
using DRMCheckIn.Services;
using System.Text.Json;

namespace DRMCheckIn.Controllers
{
    public class HomeController : Controller
    {
        private readonly IHttpClientFactory _httpClientFactory;

        private readonly DRMService _drmService;

        public HomeController(IHttpClientFactory httpClientFactory, DRMService drmService)
        {
            _httpClientFactory = httpClientFactory;
            _drmService = drmService;
        }

        private static readonly TimeSpan DefaultStart = new(7, 0, 0);
        private static readonly TimeSpan DefaultEnd = new(17, 0, 0);

        // ตรวจเวลา Check-In (เวลาไทย UTC+7) ก่อนเข้าทุกหน้า ยกเว้นหน้า Error / Closed
        public override void OnActionExecuting(ActionExecutingContext context)
        {
            var action = context.ActionDescriptor.RouteValues["action"];
            if (action != nameof(Error) && action != nameof(Closed))
            {
                var reason = GetClosedReason();
                if (reason != null)
                {
                    context.Result = RedirectToAction(nameof(Closed), new { reason });
                }
            }
            base.OnActionExecuting(context);
        }

        public IActionResult Index()
        {
            ViewBag.StartTime = GetTime("StartTime", DefaultStart).ToString(@"hh\:mm");
            ViewBag.EndTime = GetTime("EndTime", DefaultEnd).ToString(@"hh\:mm");

            // เขียน cookie เฉพาะเมื่อมี token ใน URL ไม่งั้นการ reload (ไม่มี ?token) จะเขียนทับเป็นค่าว่าง
            string token = Request.Query["token"].ToString();
            if (!string.IsNullOrEmpty(token))
            {
                // token ใน URL หมดอายุแล้ว -> ไม่เก็บ cookie แล้วแสดงหน้า Closed
                if (IsTokenExpired(token))
                {
                    ViewBag.Reason = "expired";
                    return View(nameof(Closed));
                }
                Response.Cookies.Append("token", token);
            }
            else if (string.IsNullOrEmpty(Request.Cookies["token"]))
            {
                // ไม่พบ token ทั้งใน URL และ cookie -> แสดงหน้า Closed แล้วบังคับออก เหมือนหมดเวลา
                ViewBag.Reason = "notoken";
                return View(nameof(Closed));
            }

            else if (IsTokenExpired(Request.Cookies["token"]))
            {
                // token ใน cookie หมดอายุแล้ว
                ViewBag.Reason = "expired";
                return View(nameof(Closed));
            }

            return View();
        }

        public IActionResult Privacy()
        {
            return View();
        }

        // reason ถูกคำนวณใหม่จากเวลาปัจจุบัน ไม่เชื่อค่าจาก query string
        public IActionResult Closed()
        {
            ViewBag.Reason = GetClosedReason() ?? "late";
            ViewBag.StartTime = GetTime("StartTime", DefaultStart).ToString(@"hh\:mm");
            ViewBag.EndTime = GetTime("EndTime", DefaultEnd).ToString(@"hh\:mm");
            return View();
        }

        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }

        // null = อยู่ในช่วงเวลา, "early" = ยังไม่ถึง StartTime, "late" = เลย EndTime
        private static string? GetClosedReason()
        {
            var start = GetTime("StartTime", DefaultStart);
            var end = GetTime("EndTime", DefaultEnd);
            var now = DateTime.UtcNow.AddHours(7).TimeOfDay; // เวลาไทย
            if (now < start) return "early";
            if (now > end) return "late";
            return null;
        }

        // อ่านจาก environment variable (StartTime / EndTime) รองรับรูปแบบ "07.00" และ "07:00"
        private static TimeSpan GetTime(string envName, TimeSpan fallback)
        {
            var value = Environment.GetEnvironmentVariable(envName)?.Trim().Replace('.', ':');
            return TimeSpan.TryParseExact(value, new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var t)
                ? t : fallback;
        }
        private static bool IsTokenExpired(string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return false;
            var parts = token.Split('.');
            if (parts.Length != 3) return false;
            try
            {
                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                using var doc = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(payload));
                if (doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds))
                {
                    return DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= seconds;
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is System.Text.Json.JsonException)
            {
            }
            return false;
        }

        [HttpGet]
        public async Task<IActionResult> GetCalendar(string token)
        {
            var apiDomain = Environment.GetEnvironmentVariable("APIDomain")?.TrimEnd('/');
            var bearer = Environment.GetEnvironmentVariable("ApiBearerToken");
            if (string.IsNullOrEmpty(apiDomain) || string.IsNullOrEmpty(bearer))
            {
                return StatusCode(500, new { status = "error", message = "APIDomain or ApiBearerToken is not configured." });
            }

            var url = $"{apiDomain}/DrmCheckIn/api/GetCalendar?token={Uri.EscapeDataString(token ?? string.Empty)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);

            try
            {
                var client = _httpClientFactory.CreateClient("DRMApi");
                using var response = await client.SendAsync(request);
                var body = await response.Content.ReadAsStringAsync();
                return new ContentResult
                {
                    Content = body,
                    ContentType = "application/json; charset=utf-8",
                    StatusCode = (int)response.StatusCode
                };
            }
            catch (HttpRequestException)
            {
                return StatusCode(502, new { status = "error", message = "Cannot reach the calendar API." });
            }
            catch (TaskCanceledException)
            {
                return StatusCode(504, new { status = "error", message = "Calendar API timed out." });
            }
        }

        [HttpPost]
        public async Task<IActionResult> PostFile([FromBody] PostFile request)
        {
            try
            {
                request.created_by =
                    HttpContext.Session.GetString("personalId")
                    ?? "";

                var result =
                    await _drmService.PostFile(request);

                if (!result.Success)
                {
                    return Ok(new
                    {
                        status = "error",
                        message =
                            $"API responded with status code: {result.StatusCode}"
                    });
                }

                return Ok(new
                {
                    status = "success",
                    id = result.FileId,
                    data = result.Response
                });
            }
            catch (Exception ex)
            {
                return Ok(new
                {
                    status = "error",
                    message = ex.Message
                });
            }
        }

        // อัปโหลดรูปเข้า DMS (type = checkin) แล้วบันทึกลง tblFile คืน id ของไฟล์ (null = ไม่สำเร็จ)
        private async Task<(long? Id, string? Error)> SaveCheckInPhoto(
            CheckInPhoto? photo, string fileName, string traceId, string createdBy)
        {
            if (photo == null || string.IsNullOrWhiteSpace(photo.Data))
            {
                return (null, $"ไม่พบข้อมูลรูป {fileName}");
            }

            // รองรับทั้ง data URL ("data:image/jpeg;base64,...") และ base64 ล้วน
            var data = photo.Data;
            var comma = data.IndexOf(',');
            if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
            {
                data = data[(comma + 1)..];
            }

            var upload = await _drmService.UploadDmsFile(new UploadDmsFileRequest
            {
                Type = "checkin",
                TraceId = traceId,
                Remark = "อัปโหลดจาก DRMCheckIn",
                File = new UploadDmsFileItem
                {
                    Name = fileName,
                    ContentType = "image/jpeg",
                    Data = data
                }
            });

            string status = "", docFileId = "", returnedName = fileName;
            try
            {
                using var doc = JsonDocument.Parse(upload.Body);
                var root = doc.RootElement;
                if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                    status = st.GetString() ?? "";
                if (root.TryGetProperty("doc_file_id", out var d) && d.ValueKind == JsonValueKind.String)
                    docFileId = d.GetString() ?? "";
                if (root.TryGetProperty("fileName", out var fn) && fn.ValueKind == JsonValueKind.String)
                    returnedName = fn.GetString() ?? fileName;
            }
            catch (JsonException)
            {
            }

            if (upload.StatusCode != 200 || status != "success" || string.IsNullOrWhiteSpace(docFileId))
            {
                return (null, $"อัปโหลดรูป {fileName} ไม่สำเร็จ");
            }

            var file = await _drmService.PostFile(new PostFile
            {
                name = returnedName,
                path = returnedName,
                created_by = createdBy,
                dms_doc_file_id = docFileId
            });

            if (!file.Success || file.FileId <= 0)
            {
                return (null, $"บันทึกรูป {fileName} ไม่สำเร็จ (API status {file.StatusCode}, fileId {file.FileId}): {file.Response}");
            }

            return (file.FileId, null);
        }

        // บันทึก Check-in: อัปโหลดรูปทั้งหมด (type = checkin) แล้วบันทึก PlanDetail ผูก id ของรูป
        [HttpPost]
        public async Task<IActionResult> PostCheckIn([FromBody] CheckInRequest request)
        {
            try
            {
                if (request == null || string.IsNullOrWhiteSpace(request.Uuid))
                {
                    return Ok(new { status = "error", message = "ไม่พบข้อมูล Plan" });
                }

                // personalCode เก็บใน cookie ตอนโหลดข้อมูล GetCalendar
                var createdBy = Request.Cookies["personalCode"]?.Trim() ?? "";
                if (string.IsNullOrEmpty(createdBy))
                {
                    return Ok(new { status = "error", message = "ไม่พบรหัสผู้ใช้ (personalCode)" });
                }
                var stamp = DateTime.Now.ToString("ddMMyyyyHHmmssfff");

                var selfie = await SaveCheckInPhoto(request.Selfie, "selfie.jpg", $"CHECKIN-{request.Uuid}-{stamp}-selfie", createdBy);
                if (selfie.Id == null) return Ok(new { status = "error", message = selfie.Error });

                var tent = await SaveCheckInPhoto(request.Tent, "tent.jpg", $"CHECKIN-{request.Uuid}-{stamp}-tent", createdBy);
                if (tent.Id == null) return Ok(new { status = "error", message = tent.Error });

                var otherIds = new List<long>();
                for (int i = 0; i < request.Others.Count; i++)
                {
                    var other = await SaveCheckInPhoto(request.Others[i], $"other-{i + 1}.jpg", $"CHECKIN-{request.Uuid}-{stamp}-other{i + 1}", createdBy);
                    if (other.Id == null) return Ok(new { status = "error", message = other.Error });
                    otherIds.Add(other.Id.Value);
                }

                var plan = await _drmService.PostPlanDetail(new Dictionary<string, object?>
                {
                    ["Uuid"] = request.Uuid,
                    ["Status"] = "checkin",
                    ["OtherImg"] = otherIds.Count > 0 ? string.Join(",", otherIds) : null,
                    ["CreateBy"] = createdBy,
                    ["Location"] = request.Location,
                    ["CheckInDate"] = request.CheckInDate,
                    ["TentImg"] = tent.Id.Value,
                    ["SelfieImg"] = selfie.Id.Value
                });

                if (plan.StatusCode < 200 || plan.StatusCode >= 300)
                {
                    return Ok(new { status = "error", message = $"บันทึก Check-in ไม่สำเร็จ (API status {plan.StatusCode})" });
                }

                return Ok(new
                {
                    status = "success",
                    selfie = selfie.Id.Value,
                    tent = tent.Id.Value,
                    others = otherIds
                });
            }
            catch (Exception ex)
            {
                return Ok(new { status = "error", message = ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetPlanDetail(string uuid)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(uuid)) return Content("[]", "application/json");
                var raw = await _drmService.GetPlanDetail(uuid);
                return Content(string.IsNullOrWhiteSpace(raw) ? "[]" : raw, "application/json");
            }
            catch (Exception ex)
            {
                return StatusCode(502, new { status = "error", message = ex.Message });
            }
        }

        // แสดงรูป Check-in จาก id ของ tblFile (ไม่เปิดเผย doc_file_id ของ DMS ให้ client)
        [HttpGet]
        public async Task<IActionResult> CheckInImage(long id)
        {
            try
            {
                if (id <= 0) return NotFound();

                var raw = await _drmService.GetFile(id);
                string docFileId = "";
                using (var doc = JsonDocument.Parse(raw))
                {
                    var root = doc.RootElement;
                    var row = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0
                        ? root[0] : root;
                    if (row.ValueKind == JsonValueKind.Object
                        && row.TryGetProperty("dms_doc_file_id", out var d)
                        && d.ValueKind == JsonValueKind.String)
                    {
                        docFileId = d.GetString() ?? "";
                    }
                }
                if (string.IsNullOrWhiteSpace(docFileId)) return NotFound();

                var (bytes, contentType) = await FetchDmsFileAsync(docFileId, "checkin");
                if (bytes == null) return NotFound();

                Response.Headers.CacheControl = "private";
                return File(bytes, contentType.StartsWith("image/") ? contentType : "image/jpeg");
            }
            catch
            {
                return NotFound();
            }
        }

        [HttpGet]
        public async Task<IActionResult> getFile(string Id)
        {
            try
            {
                // รองรับได้ทั้งไอดีเดียว ("12") และหลายไอดีคั่นด้วยจุลภาค ("12,34,56")
                var ids = (Id ?? "")
                    .Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => long.TryParse(s, out var n) && n > 0)
                    .Select(long.Parse)
                    .Distinct()
                    .ToList();

                if (ids.Count == 0)
                {
                    return Content("[]", "application/json");
                }

                // ดึงข้อมูลไฟล์ของแต่ละไอดีแล้วรวมเป็น array เดียว โดยคงลำดับตามที่ส่งมา
                var merged = new List<JsonElement>();

                foreach (var fileId in ids)
                {
                    var raw = await _drmService.GetFile(fileId);
                    if (string.IsNullOrWhiteSpace(raw)) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(raw);
                        var root = doc.RootElement;

                        if (root.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in root.EnumerateArray())
                            {
                                merged.Add(item.Clone());
                            }
                        }
                        else if (root.ValueKind == JsonValueKind.Object)
                        {
                            // เผื่อ backend ห่อผลลัพธ์ไว้ใน data/result
                            if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in dataEl.EnumerateArray())
                                    merged.Add(item.Clone());
                            }
                            else if (root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in resultEl.EnumerateArray())
                                    merged.Add(item.Clone());
                            }
                            else
                            {
                                merged.Add(root.Clone());
                            }
                        }
                    }
                    catch
                    {
                        // ข้าม response ที่ไม่ใช่ JSON ที่ถูกต้อง
                    }
                }

                var json = JsonSerializer.Serialize(merged);
                return Content(json, "application/json");
            }
            catch (Exception ex)
            {
                return Content(
                    $"\"เกิดข้อผิดพลาดในการโหลดข้อมูล: {ex.Message}\"",
                    "application/json");
            }
        }

        [HttpPost]
        public async Task<IActionResult> UploadCampaignFile(
            IFormFile file,
            string campaignCode)
        {
            Console.WriteLine($"เข้า UploadCampaignFile");
            //SaveToDMS
            try
            {
                if (file == null || file.Length == 0)
                {
                    return Ok(new
                    {
                        status = "error",
                        message = "กรุณาเลือกไฟล์"
                    });
                }

                if (string.IsNullOrWhiteSpace(campaignCode))
                {
                    return Ok(new
                    {
                        status = "error",
                        message =
                            "ไม่พบรหัสแคมเปญ กรุณาเลือกหรือสร้างแคมเปญก่อนแนบเอกสาร"
                    });
                }

                string traceId = $"CRM-{campaignCode}-{DateTime.Now:ddMMyyyyHHmmssfff}";
                string remark = $"อัปโหลดจาก DRMCheckIn แคมเปญ {campaignCode}";

                string originalFileName = Path.GetFileName(file.FileName);

                byte[] fileBytes;
                await using (var fileStream = file.OpenReadStream())
                using (var memory = new MemoryStream())
                {
                    await fileStream.CopyToAsync(memory);
                    fileBytes = memory.ToArray();
                }

                // ส่งไฟล์ผ่าน Backend (Backend ขอ token และคุยกับ DMS เอง) type = campaign
                var uploadResult = await _drmService.UploadDmsFile(new UploadDmsFileRequest
                {
                    Type = "campaign",
                    TraceId = traceId,
                    Remark = remark,
                    File = new UploadDmsFileItem
                    {
                        Name = originalFileName,
                        ContentType = string.IsNullOrWhiteSpace(file.ContentType)
                            ? "application/pdf"
                            : file.ContentType,
                        Data = Convert.ToBase64String(fileBytes)
                    }
                });
                string dmsBody = uploadResult.Body;
                Console.WriteLine($"uploadDmsFile : HTTP {uploadResult.StatusCode}");

                string uploadStatus = "";
                string uploadCode = "";
                int dmsStatusCode = 502;
                string errorData = dmsBody;
                string spFileId = "";
                string docFileId = "";
                string returnedFileName = originalFileName;

                try
                {
                    using var doc = JsonDocument.Parse(dmsBody);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String)
                        uploadStatus = st.GetString() ?? "";

                    if (root.TryGetProperty("code", out var cd) && cd.ValueKind == JsonValueKind.String)
                        uploadCode = cd.GetString() ?? "";

                    if (root.TryGetProperty("dmsStatus", out var ds) && ds.ValueKind == JsonValueKind.Number
                        && ds.TryGetInt32(out var dsValue))
                        dmsStatusCode = dsValue;

                    if (root.TryGetProperty("data", out var dt))
                        errorData = dt.ValueKind == JsonValueKind.String
                            ? dt.GetString() ?? ""
                            : dt.GetRawText();

                    if (root.TryGetProperty("sp_file_id", out var sp) && sp.ValueKind == JsonValueKind.String)
                        spFileId = sp.GetString() ?? "";

                    if (root.TryGetProperty("doc_file_id", out var docId) && docId.ValueKind == JsonValueKind.String)
                        docFileId = docId.GetString() ?? "";

                    if (root.TryGetProperty("fileName", out var fn) && fn.ValueKind == JsonValueKind.String)
                        returnedFileName = fn.GetString() ?? originalFileName;
                }
                catch
                {
                    // ถ้า parse ไม่ได้ ถือว่าอัปโหลดไม่สำเร็จ และส่ง raw body กลับไปให้ฝั่ง client จัดการ
                }

                if (uploadCode == "DMS_NO_DOC_FILE_ID")
                {
                    return Ok(new
                    {
                        status = "error",
                        message = "อัปโหลดไป DMS สำเร็จ แต่ไม่พบ doc_file_id ใน response",
                        data = errorData
                    });
                }

                if (uploadResult.StatusCode != 200 || uploadStatus != "success")
                {
                    return Ok(new
                    {
                        status = "error",
                        message =
                            $"อัปโหลดไปยัง DMS ไม่สำเร็จ (HTTP {dmsStatusCode})",
                        data = errorData
                    });
                }

                if (string.IsNullOrWhiteSpace(docFileId))
                {
                    return Ok(new
                    {
                        status = "error",
                        message = "อัปโหลดไป DMS สำเร็จ แต่ไม่พบ doc_file_id ใน response",
                        data = dmsBody
                    });
                }

                var postFileRequest = new PostFile
                {
                    name = returnedFileName,
                    path = returnedFileName,
                    created_by = HttpContext.Session.GetString("personalId") ?? "",
                    dms_doc_file_id = docFileId
                };

                // บันทึก file record เพื่อดึง id (ตัวเลข) กลับมาใช้ผูกกับ campaign เหมือนเดิม
                var fileResult = await _drmService.PostFile(postFileRequest);

                if (!fileResult.Success)
                {
                    return Ok(new
                    {
                        status = "error",
                        message = $"บันทึกไฟล์ไม่สำเร็จ (API status {fileResult.StatusCode})",
                        data = dmsBody
                    });
                }

                return Ok(new
                {
                    status = "success",
                    id = fileResult.FileId,
                    name = returnedFileName,
                    path = returnedFileName,
                    sp_file_id = spFileId,
                    doc_file_id = docFileId,
                    dms_doc_file_id = docFileId,
                    traceId = traceId,
                    data = fileResult.Response
                });
            }
            catch (Exception ex)
            {
                return Ok(new
                {
                    status = "error",
                    message = ex.Message
                });
            }

        }

        [HttpGet]
        public async Task<IActionResult> DownloadFile(
            string filePath,
            string? fileName = null)
        {
            // DownloadFromDMS
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return NotFound("File path is empty.");
                }

                var (dmsBytes, dmsContentType) = await FetchDmsFileAsync(filePath, "");
                if (dmsBytes == null)
                {
                    return NotFound("File not found on DMS.");
                }

                string dmsDownloadName =
                    !string.IsNullOrWhiteSpace(fileName)
                        ? fileName
                        : "download";

                return File(dmsBytes, dmsContentType, dmsDownloadName);
            }
            catch (Exception ex)
            {
                return BadRequest(
                    "Error downloading file: " + ex.Message);
            }

        }

        [HttpGet]
        public async Task<IActionResult> PreviewFile(string filePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return NotFound("File path is empty.");
                }

                // PreviewFromDMS
                var (dmsBytes, dmsContentType) = await FetchDmsFileAsync(filePath, "");
                if (dmsBytes == null)
                {
                    return NotFound("File not found on DMS.");
                }

                return File(dmsBytes, dmsContentType);
            }
            catch (Exception ex)
            {
                return BadRequest(
                    "Error previewing file: " + ex.Message);
            }

        }

        private async Task<(byte[]? Bytes, string ContentType)> FetchDmsFileAsync(string docFileId, string type)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(docFileId))
                {
                    return (null, "application/octet-stream");
                }

                // ดึงไฟล์ผ่าน Backend (Backend ขอ token และคุยกับ DMS เอง) type = campaign
                var result = await _drmService.GetDmsFile(type, docFileId);
                if (result.StatusCode != 200)
                {
                    return (null, "application/octet-stream");
                }

                return (result.Bytes, result.ContentType ?? "application/pdf");
            }
            catch
            {
                return (null, "application/octet-stream");
            }
        }

        [HttpPut]
        public async Task<IActionResult> DeleteFile(long Id)
        {
            try
            {
                var result =
                    await _drmService.DeleteFile(Id);

                if (!result.Success)
                {
                    return Ok(new
                    {
                        status = "error",
                        message =
                            $"API responded with status code: {result.StatusCode}",
                        detail = result.Response
                    });
                }

                return Ok(new
                {
                    status = "success",
                    data = result.Response
                });
            }
            catch (Exception ex)
            {
                return Ok(new
                {
                    status = "error",
                    message = "Error updating file: " + ex.Message
                });
            }
        }


    }
}
