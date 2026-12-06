# Thanh toán qua Kalo Pay

Kalo Pay là cổng đối soát chuyển khoản tự host (giống Casso/SePay): khách quét VietQR chuyển thẳng vào tài khoản ngân hàng
của shop, Kalo Pay đọc email biến động số dư, khớp mã thanh toán rồi gọi webhook của Kinetic3D. Hợp đồng API:
`docs/API.md` của repo private `khuongdp1402/kalo-pay-gateway`.

Trong giai đoạn so sánh, Casso vẫn chạy song song. Công tắc `PAYMENT_PROVIDER` chỉ quyết định đơn hàng/nạp credit **mới**
dùng QR của bên nào; webhook Casso (`/api/payments/casso-webhook`) vẫn hoạt động như cũ.

## 1. Tạo app trong dashboard Kalo Pay

1. Đăng nhập dashboard Kalo Pay, chọn merchant của shop, tạo app mới tên `Kinetic3D`.
2. `code_prefix`: **`KN`** (mã chuyển khoản sẽ có dạng `KN8F3K2A`).
3. Gắn tài khoản ngân hàng mặc định cho app (thiếu thì API trả `no_bank_account`).
4. Webhook URL: `https://<api-domain>/api/payments/kalopay-webhook` (domain công khai của backend .NET, HTTPS).
5. Lưu lại 3 giá trị (chỉ hiện một lần): khóa API (`kp_test_...` để thử, `kp_live_...` để chạy thật) và webhook secret.

## 2. Cấu hình backend (`.env` cạnh `docker-compose.yml`)

```env
PAYMENT_PROVIDER=KaloPay
KALOPAY_BASE_URL=https://pay.<domain>
KALOPAY_API_KEY=kp_test_...        # hoặc kp_live_...
KALOPAY_WEBHOOK_SECRET=...
KALOPAY_LIVEMODE=false             # true khi dùng khóa kp_live_
```

- API kiểm tra khi khởi động: thiếu hoặc sai một giá trị (URL, tiền tố khóa, secret, `LIVEMODE` không khớp loại khóa)
  thì backend dừng và báo tên biến. Không bao giờ commit giá trị thật.
- Khởi động lại: `docker compose up -d --build backend frontend`. Migration `AddKaloPay` tự chạy khi backend lên
  (thêm 3 cột `KaloPay*` vào `Orders`, bảng `CreditTopups` và `PaymentWebhookEvents`).

## 3. Chạy thử với khóa test

1. Đặt hàng trên storefront, chọn "Chuyển khoản QR": trang xác nhận hiện QR, ngân hàng và nội dung `KN......` lấy từ Kalo Pay.
2. Trong dashboard Kalo Pay bấm "Giả lập đã trả" (hoặc `POST /v1/payments/:id/simulate`).
3. Webhook về: đơn chuyển `Pending` → `Processing`, xưởng nhận Telegram, đơn được đồng bộ sang Kalo CRM.
4. Nạp credit: chọn gói → QR Kalo Pay → giả lập đã trả → credit được cộng ở server, modal tự chuyển sang "thành công".

Khi đã ổn, đổi sang khóa `kp_live_...` và `KALOPAY_LIVEMODE=true`.

## 4. Cách xử lý

- Webhook kiểm chữ ký `X-KaloPay-Signature` (HMAC-SHA256 trên `"{timestamp}.{raw body}"`, lệch quá 300 s là từ chối),
  bỏ qua sự kiện đã xử lý (bảng `PaymentWebhookEvents`), kiểm `livemode` và `amount_received ≥ tổng đơn`.
- Đơn chỉ được khớp khi cả `order_ref` (mã đơn `KN3D-...`) lẫn mã payment Kalo Pay lưu trên đơn đều trùng.
- `payment.underpaid` / `payment.expired`: chỉ ghi chú vào đơn, không đổi trạng thái. Tiền về trễ vẫn được xác nhận
  (`paid_late`) nếu đơn còn `Pending`.
- Khách bấm "Xác nhận đã chuyển khoản": backend hỏi thẳng Kalo Pay (`GET /v1/payments/:id`, tối đa 1 lần/10 s mỗi payment)
  phòng khi webhook trễ.
- Đơn COD không tạo payment Kalo Pay.

## 5. Quay lại Casso

Đặt `PAYMENT_PROVIDER=Casso` và khởi động lại. Giữ nguyên các biến `KALOPAY_*` để payment Kalo Pay còn đang chờ vẫn được
xác nhận qua webhook; chỉ xóa chúng khi không còn payment nào đang chờ.
