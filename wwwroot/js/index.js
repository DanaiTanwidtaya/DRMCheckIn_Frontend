(function () {
    'use strict';

    var REQUIRED = ['selfie', 'tent'];
    var TIME_ZONE = 'Asia/Bangkok'; // เวลาไทย (UTC+7) กำหนดตรง ๆ ไม่ขึ้นกับเวลาเครื่อง
    var MAX_SIDE = 1280; // ย่อรูปก่อนเก็บเพื่อลดขนาด
    var MAX_BYTES = 5 * 1024 * 1024; // ขนาดไฟล์รูปสูงสุด 5 MB

    var btnCheckIn = document.getElementById('btnCheckIn');
    var alertBox = document.getElementById('alertBox');
    var result = document.getElementById('result');
    var hint = document.getElementById('ciHint');
    var otherList = document.getElementById('otherList');
    var btnAddOther = document.getElementById('btnAddOther');

    var photos = { selfie: null, tent: null };
    var others = [];
    var planUuid = null;
    var checkedIn = false;
    var personalCode = null;

    function getCookie(name) {
        var match = document.cookie
            .split('; ')
            .find(function (row) { return row.indexOf(name + '=') === 0; });
        return match ? decodeURIComponent(match.substring(name.length + 1)) : null;
    }

    // บังคับออกจากเว็บ (เหมือนหน้า Closed.cshtml)
    function leave() {
        window.close();
        window.location.replace('about:blank');
    }

    // ลิงก์ (token) หมดอายุ: แจ้งเตือนแล้วบังคับออกจากเว็บ เหมือนหน้า Closed.cshtml
    function handleTokenExpired() {
        forceLeave('ลิงก์หมดอายุ', '');
    }

    // แจ้งเตือนด้วย SweetAlert แล้วบังคับออกจากเว็บ เหมือนหน้า Closed.cshtml
    function forceLeave(title, text) {
        if (!window.Swal) {
            alert(title + ' ' + text);
            leave();
            return;
        }
        Swal.fire({
            icon: 'warning',
            title: title,
            text: text,
            confirmButtonText: 'ตกลง',
            confirmButtonColor: '#0d6efd',
            allowOutsideClick: false,
            allowEscapeKey: false,
            heightAuto: false,
            scrollbarPadding: false
        }).then(leave);
    }

    async function getCalendar() {
        var token = getCookie('token');
        if (!token) {
            return null;
        }
        var response = await fetch('/Home/GetCalendar?token=' + encodeURIComponent(token), {
            method: 'GET'
        });
        var res = await response.json().catch(function () { return null; });
        if (!response.ok || !res || res.status === 'error' || res.code === 'TOKEN_EXPIRED') {
            var err = new Error((res && res.message) || ('HTTP ' + response.status));
            err.code = res && res.code;
            throw err;
        }
        var data = res.data;
        planUuid = res.uuid || null;
        personalCode = res.personalCode != null ? String(res.personalCode) : null;
        if (personalCode) {
            document.cookie = 'personalCode=' + encodeURIComponent(personalCode) +
                '; path=/; SameSite=Lax' + (location.protocol === 'https:' ? '; Secure' : '');
        }
        console.log('getCalendar_data', data);
        return data;
    }

    // Loading overlay (นับจำนวนงานที่กำลังรอ เพื่อให้ซ้อนกันได้)
    var loadingEl = document.getElementById('loadingOverlay');
    var loadingText = document.getElementById('loadingText');
    var loadingCount = 0;
    function showLoading(msg) {
        loadingCount++;
        if (!loadingEl) return;
        loadingText.textContent = msg || 'กำลังโหลด...';
        loadingEl.classList.remove('d-none');
    }
    function hideLoading() {
        loadingCount = Math.max(0, loadingCount - 1);
        if (loadingEl && loadingCount === 0) loadingEl.classList.add('d-none');
    }

    function showAlert(msg) {
        alertBox.textContent = msg;
        alertBox.classList.remove('d-none');
    }
    function hideAlert() { alertBox.classList.add('d-none'); }

    function formatThaiDate(date) {
        const p = new Intl.DateTimeFormat('th-TH-u-ca-buddhist', {
            timeZone: 'UTC',
            weekday: 'short',
            day: 'numeric',
            month: 'long',
            year: 'numeric'
        }).formatToParts(date).reduce(function (o, x) {
            o[x.type] = x.value;
            return o;
        }, {});

        return `${p.weekday} ${p.day} ${p.month} ${p.year}`;
    }

    // รูปแบบเวลาไทย: dd/MM/yyyy HH:mm:ss (ปี พ.ศ.)
    function formatThaiTime(date) {
        var p = new Intl.DateTimeFormat('th-TH-u-ca-buddhist', {
            timeZone: TIME_ZONE,
            year: 'numeric', month: '2-digit', day: '2-digit',
            hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false
        }).formatToParts(date).reduce(function (o, x) { o[x.type] = x.value; return o; }, {});
        var hour = p.hour === '24' ? '00' : p.hour;
        return p.day + '/' + p.month + '/' + p.year + ' ' + hour + ':' + p.minute + ':' + p.second + ' (เวลาไทย)';
    }

    // กล้องสด: ถ่ายได้จากกล้องเท่านั้น ไม่มีการเลือกไฟล์
    var overlay = document.getElementById('camOverlay');
    var camVideo = document.getElementById('camVideo');
    var camMsg = document.getElementById('camMsg');
    var camCanvas = document.getElementById('camCanvas');
    var camShoot = document.getElementById('camShoot');
    var camCancel = document.getElementById('camCancel');
    var camStream = null;
    var camDone = null;

    function stopCamera() {
        if (camStream) camStream.getTracks().forEach(function (t) { t.stop(); });
        camStream = null;
        camVideo.srcObject = null;
        overlay.classList.add('d-none');
        camDone = null;
    }

    // facing: 'user' = กล้องหน้า, 'environment' = กล้องหลัง; onPhoto(dataUrl)
    // async function takePhoto(facing, onPhoto) {
    //     hideAlert();
    //     if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) {
    //         showAlert('เบราว์เซอร์นี้ไม่รองรับกล้อง หรือต้องเปิดผ่าน HTTPS');
    //         return;
    //     }
    //     camMsg.classList.add('d-none');
    //     camShoot.disabled = true;
    //     overlay.classList.remove('d-none');
    //     camDone = onPhoto;
    //     showLoading('กำลังเปิดกล้อง...');
    //     try {
    //         camStream = await navigator.mediaDevices.getUserMedia({
    //             video: { facingMode: { ideal: facing } }, audio: false
    //         });
    //         camVideo.srcObject = camStream;
    //         camShoot.disabled = false;
    //     } catch (e) {
    //         stopCamera();
    //         showAlert('ไม่สามารถเปิดกล้องได้ กรุณาอนุญาตการใช้กล้อง');
    //     } finally {
    //         hideLoading();
    //     }
    // }


    async function takePhoto(facing, onPhoto) {
        hideAlert();

        // ตรวจสอบ Secure Context
        if (!window.isSecureContext) {
            showAlert(
                'กรุณาตั้งค่า Insecure Origins ใน Chrome/Edge'
            );
            console.error('Not a Secure Context:', location.origin);
            return;
        }

        // ตรวจสอบ Camera API
        if (!navigator.mediaDevices?.getUserMedia) {
            showAlert('เบราว์เซอร์ไม่รองรับ Camera API');
            return;
        }

        camMsg.classList.add('d-none');
        camShoot.disabled = true;
        overlay.classList.remove('d-none');
        camDone = onPhoto;

        showLoading('กำลังเปิดกล้อง...');

        try {
            camStream = await navigator.mediaDevices.getUserMedia({
                video: {
                    facingMode: { ideal: facing }
                },
                audio: false
            });

            camVideo.srcObject = camStream;

            await camVideo.play();

            camShoot.disabled = false;

        } catch (e) {
            stopCamera();

            console.error('Camera Error:', e.name, e.message);

            let message = 'ไม่สามารถเปิดกล้องได้';

            switch (e.name) {
                case 'NotAllowedError':
                    message = 'ไม่ได้รับอนุญาตให้ใช้กล้อง กรุณาตรวจสอบสิทธิ์ Camera';
                    break;

                case 'NotFoundError':
                    message = 'ไม่พบกล้องในอุปกรณ์';
                    break;

                case 'NotReadableError':
                    message = 'กล้องกำลังถูกใช้งานโดยโปรแกรมอื่น';
                    break;

                case 'OverconstrainedError':
                    message = 'ไม่พบกล้องที่ตรงกับเงื่อนไข';
                    break;

                case 'SecurityError':
                    message = 'Browser ไม่อนุญาตให้เข้าถึงกล้อง เนื่องจากข้อจำกัดด้านความปลอดภัย';
                    break;
            }

            showAlert(message);

        } finally {
            hideLoading();
        }
    }

    // ขนาดไฟล์จริง (byte) ของ data URL แบบ base64
    function dataUrlBytes(dataUrl) {
        var b64 = dataUrl.slice(dataUrl.indexOf(',') + 1);
        var pad = b64.endsWith('==') ? 2 : (b64.endsWith('=') ? 1 : 0);
        return Math.floor(b64.length * 3 / 4) - pad;
    }

    // แปลงรูปบน canvas เป็น JPEG ไม่เกิน MAX_BYTES: ลดคุณภาพก่อน ถ้ายังเกินค่อยลดขนาดภาพ
    function toJpegUnderLimit(source, canvas) {
        var quality = 0.85;
        var src = canvas.toDataURL('image/jpeg', quality);
        while (dataUrlBytes(src) > MAX_BYTES) {
            if (quality > 0.5) {
                quality -= 0.1;
            } else {
                canvas.width = Math.max(1, Math.round(canvas.width * 0.8));
                canvas.height = Math.max(1, Math.round(canvas.height * 0.8));
                canvas.getContext('2d').drawImage(source, 0, 0, canvas.width, canvas.height);
                if (canvas.width < 200) break;
            }
            src = canvas.toDataURL('image/jpeg', quality);
        }
        return src;
    }

    camShoot.addEventListener('click', function () {
        if (!camStream || !camVideo.videoWidth) return;
        var scale = Math.min(1, MAX_SIDE / Math.max(camVideo.videoWidth, camVideo.videoHeight));
        camCanvas.width = Math.round(camVideo.videoWidth * scale);
        camCanvas.height = Math.round(camVideo.videoHeight * scale);
        camCanvas.getContext('2d').drawImage(camVideo, 0, 0, camCanvas.width, camCanvas.height);
        var src = toJpegUnderLimit(camVideo, camCanvas);
        var cb = camDone;
        stopCamera();
        if (cb) cb(src);
    });
    camCancel.addEventListener('click', stopCamera);
    window.addEventListener('beforeunload', stopCamera);
    function makePhoto(src) {
        var now = new Date();
        return { src: src, time: formatThaiTime(now), timestampUtc: new Date(now.getTime() + (7 * 60 * 60 * 1000)).toISOString().slice(0, 19).replace('T', ' ') };
    }

    function updateHint() {
        var done = REQUIRED.filter(function (k) { return photos[k]; }).length;
        hint.textContent = done === REQUIRED.length
            ? 'ถ่ายภาพครบแล้ว พร้อมบันทึก'
            : 'ถ่ายภาพให้ครบทั้ง ' + REQUIRED.length + ' รูป (ตอนนี้ ' + done + ')';
    }

    // ช่องรูปบังคับ (เซลฟี่ / เต็นท์)
    var FACING = { selfie: 'user', tent: 'environment' };
    REQUIRED.forEach(function (key) {
        var slot = document.querySelector('.ci-slot[data-slot="' + key + '"]');
        var btn = slot.querySelector('.ci-btn-shot');
        var preview = slot.querySelector('.ci-slot-preview');
        var img = preview.querySelector('img');

        btn.addEventListener('click', function () {
            takePhoto(FACING[key], function (src) {
                photos[key] = makePhoto(src);
                img.src = src;
                preview.classList.remove('d-none');
                slot.classList.add('has-photo');
                btn.textContent = 'ถ่ายใหม่';
                updateHint();
            });
        });
    });
    // รูปอื่นๆ (เพิ่มได้หลายรูป ลบได้)
    function renderOthers() {
        otherList.innerHTML = '';
        others.forEach(function (p, i) {
            var item = document.createElement('div');
            item.className = 'ci-other-item';
            var img = document.createElement('img');
            img.src = p.src;
            img.alt = 'รูปอื่นๆ ' + (i + 1);
            var del = document.createElement('button');
            del.type = 'button';
            del.className = 'ci-other-del';
            del.setAttribute('aria-label', 'ลบรูปที่ ' + (i + 1));
            del.textContent = '×';
            del.addEventListener('click', function () {
                others.splice(i, 1);
                renderOthers();
            });
            item.appendChild(img);
            item.appendChild(del);
            otherList.appendChild(item);
        });
    }

    btnAddOther.addEventListener('click', function () {
        takePhoto('environment', function (src) {
            others.push(makePhoto(src));
            renderOthers();
        });
    });

    function getPosition() {
        return new Promise(function (resolve, reject) {
            if (!navigator.geolocation) {
                reject(new Error('เบราว์เซอร์นี้ไม่รองรับ Geolocation'));
                return;
            }
            navigator.geolocation.getCurrentPosition(resolve, function (err) {
                var msg = 'ไม่สามารถดึงพิกัดได้';
                if (err.code === 1) msg = 'กรุณาอนุญาตการเข้าถึงตำแหน่ง (Location)';
                else if (err.code === 2) msg = 'ไม่พบตำแหน่งปัจจุบัน';
                else if (err.code === 3) msg = 'ดึงพิกัดหมดเวลา กรุณาลองใหม่';
                reject(new Error(msg));
            }, { enableHighAccuracy: true, timeout: 15000, maximumAge: 0 });
        });
    }

    var canCheckIn = false;

    async function checkIn() {
        hideAlert();
        result.classList.add('d-none');

        if (canCheckIn !== true) {
            var denyText = 'ไม่สามารถ Check-In ได้';
            if (window.Swal) {
                Swal.fire({ icon: 'warning', title: denyText, confirmButtonText: 'ตกลง', heightAuto: false, scrollbarPadding: false });
            } else {
                showAlert(denyText);
            }
            return;
        }

        var missing = [];
        if (!photos.selfie) missing.push('รูปเซลฟี่');
        if (!photos.tent) missing.push('รูปเต็นท์');
        if (missing.length) {
            var text = 'กรุณาถ่าย ' + missing.join(' และ ') + ' ก่อน Check-in';
            if (window.Swal) {
                Swal.fire({ icon: 'warning', title: 'ถ่ายรูปไม่ครบ', text: text, confirmButtonText: 'ตกลง', heightAuto: false, scrollbarPadding: false });
            } else {
                showAlert(text);
            }
            return;
        }

        btnCheckIn.disabled = true;
        showLoading('กำลัง Check-in...');
        try {
            var pos = await getPosition();
            var now = new Date();
            var meta = function (p) { return { time: p.time, timestampUtc: p.timestampUtc }; };
            var data = {
                time: formatThaiTime(now),
                timestampUtc: new Date(now.getTime() + (7 * 60 * 60 * 1000)).toISOString().slice(0, 19).replace('T', ' '),
                latitude: pos.coords.latitude,
                longitude: pos.coords.longitude,
                accuracy: pos.coords.accuracy,
                selfie: meta(photos.selfie),
                tent: meta(photos.tent),
                others: others.map(meta)
            };

            if (!planUuid) throw new Error('ไม่พบข้อมูล Plan');

            // ส่งรูปทั้งหมดไปบันทึก (type = checkin) พร้อมข้อมูล Plan
            var response = await fetch('/Home/PostCheckIn', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    uuid: planUuid,
                    location: data.latitude + ',' + data.longitude,
                    checkInDate: data.timestampUtc,
                    selfie: { data: photos.selfie.src },
                    tent: { data: photos.tent.src },
                    others: others.map(function (p) { return { data: p.src }; })
                })
            });
            var saved = await response.json().catch(function () { return null; });
            if (!response.ok || !saved || saved.status !== 'success') {
                throw new Error((saved && saved.message) || ('บันทึก Check-in ไม่สำเร็จ (HTTP ' + response.status + ')'));
            }

            document.getElementById('resTime').textContent = data.time;
            document.getElementById('recDate').textContent = formatThaiDate(now);
            document.getElementById('recCoord').textContent = data.latitude.toFixed(6) + ', ' + data.longitude.toFixed(6);
            document.getElementById('recTime').textContent = data.time;
            result.classList.remove('d-none');
            checkedIn = true;
        } catch (e) {
            showAlert(e.message);
        } finally {
            hideLoading();
            btnCheckIn.disabled = checkedIn;
        }
    }

    // ค่าจาก PlanDetail โดยไม่สนตัวพิมพ์เล็ก/ใหญ่ของชื่อคอลัมน์
    function pick(row, name) {
        var key = Object.keys(row).find(function (k) { return k.toLowerCase() === name.toLowerCase(); });
        return key ? row[key] : null;
    }

    function imageUrl(id) { return '/Home/CheckInImage?id=' + encodeURIComponent(id); }

    // ถ้า Plan นี้ Check-in แล้ว ให้ดึงรูปและข้อมูลที่บันทึกไว้มาแสดง และล็อกปุ่ม
    async function loadCheckIn() {
        if (!planUuid) return;
        var response = await fetch('/Home/GetPlanDetail?uuid=' + encodeURIComponent(planUuid));
        var rows = await response.json().catch(function () { return null; });
        if (!response.ok || !Array.isArray(rows) || !rows.length) return;
        var row = rows[0];

        var selfieId = pick(row, 'SelfieImg');
        var tentId = pick(row, 'TentImg');
        var otherId = pick(row, 'OtherImg');
        if (!selfieId && !tentId) return;

        [['selfie', selfieId], ['tent', tentId]].forEach(function (pair) {
            if (!pair[1]) return;
            var slot = document.querySelector('.ci-slot[data-slot="' + pair[0] + '"]');
            var preview = slot.querySelector('.ci-slot-preview');
            preview.querySelector('img').src = imageUrl(pair[1]);
            preview.classList.remove('d-none');
            slot.classList.add('has-photo');
            slot.querySelector('.ci-btn-shot').classList.add('d-none');
        });

        otherList.innerHTML = '';
        String(otherId || '').split(',').forEach(function (id, i) {
            id = id.trim();
            if (!id) return;
            var item = document.createElement('div');
            item.className = 'ci-other-item';
            var img = document.createElement('img');
            img.src = imageUrl(id);
            img.alt = 'รูปอื่นๆ ' + (i + 1);
            item.appendChild(img);
            otherList.appendChild(item);
        });
        btnAddOther.classList.add('d-none');

        var loc = String(pick(row, 'Location') || '').split(',');
        var lat = parseFloat(loc[0]);
        var lng = parseFloat(loc[1]);
        var when = pick(row, 'CheckInDate');
        var whenDate = when ? new Date(when) : null;
        if (whenDate && !isNaN(whenDate)) {
            whenDate.setHours(whenDate.getHours() - 7);
            document.getElementById('recDate').textContent = formatThaiDate(whenDate);
            document.getElementById('recTime').textContent = formatThaiTime(whenDate);
        } else {
            document.getElementById('recDate').textContent = 'Check-in แล้ว';
        }
        if (!isNaN(lat) && !isNaN(lng)) {
            document.getElementById('recCoord').textContent = lat.toFixed(6) + ', ' + lng.toFixed(6);
        }

        checkedIn = true;
        btnCheckIn.disabled = true;
        btnCheckIn.textContent = 'Check-in แล้ว';
        hint.textContent = 'Check-in เรียบร้อยแล้ว';
    }

    // กดรูปเพื่อดูแบบขยาย
    document.addEventListener('click', function (e) {
        var img = e.target.closest('.ci-slot-preview img, .ci-other-item img');
        if (!img || !img.src) return;
        Swal.fire({
            imageUrl: img.src,
            imageAlt: img.alt || '',
            showConfirmButton: false,
            showCloseButton: true,
            heightAuto: false,
            width: 'auto',
            padding: '1rem',
            background: '#000',
            customClass: { image: 'ci-zoom-img' }
        });
    });

    btnCheckIn.addEventListener('click', checkIn);

    document.getElementById('ciDate').textContent = formatThaiDate(new Date());
    updateHint();

    $(document).ready(async function () {
        
        showLoading('กำลังโหลดข้อมูล Plan...');
        let PlanData;
        try {
            PlanData = await getCalendar();
        } catch (e) {
            if (e.code === 'TOKEN_EXPIRED') {
                handleTokenExpired();
            } else {
                var notFound = /Plan link not found for token\s*(\S*)/i.exec(e.message || '');
                if (notFound) {
                    forceLeave('ไม่พบ Token', '');
                } else {
                    showAlert('โหลดข้อมูล Plan ไม่สำเร็จ: ' + e.message);
                }
            }
            return;
        } finally {
            hideLoading();
        }
        const FirstPlanData = PlanData && PlanData[0];
        console.log("PlanData", PlanData)
        if (!FirstPlanData) {
            showAlert('ไม่พบข้อมูล Plan');
            return;
        }

        function fmtTime(date) {
            return new Intl.DateTimeFormat('th-TH', {
                timeZone: 'UTC',
                hour: '2-digit',
                minute: '2-digit',
                hour12: false
            }).format(date);
        }

        canCheckIn = FirstPlanData.IsCanCheckIn === true;
        if (!canCheckIn) {
            btnCheckIn.disabled = true;
            forceLeave('ไม่สามารถ Check-In ได้', '');
            return;
        }
        console.log("PlanData",FirstPlanData)
        const start = new Date(FirstPlanData.StartDate);
        const end = new Date(FirstPlanData.EndDate);
        document.getElementById('planDatetime').textContent =
            `${formatThaiDate(start)} ${fmtTime(start)} - ${fmtTime(end)}`;
        document.getElementById('planActivity').textContent = `${FirstPlanData.ActivityName} (${FirstPlanData.ActityCode})`;
        document.getElementById('planDealer').textContent = `${FirstPlanData.DealerName} (${FirstPlanData.DealerCode})`;

        showLoading('กำลังโหลดข้อมูล Check-in...');
        try {
            await loadCheckIn();
        } catch (e) {
            showAlert('โหลดข้อมูล Check-in ไม่สำเร็จ: ' + e.message);
        } finally {
            hideLoading();
        }

    });

})();
