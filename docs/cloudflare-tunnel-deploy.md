# Hướng Dẫn Triển Khai Kinetic3D (Dùng Chung PostgreSQL & MinIO Với Winglove)

Hệ thống Kinetic3D đã được tối ưu để **dùng chung hạ tầng PostgreSQL và MinIO của Winglove**, giúp tiết kiệm tài nguyên máy, không bị trùng lặp container và dùng chung hệ sinh thái mạng Cloudflare Tunnel.

---

## 1. Cấu Trúc Hạ Tầng Chia Sẻ (Shared Infrastructure)

| Dịch Vụ | Tên Container | Nguồn | Port Host | Chi Tiết Chia Sẻ Cho Kinetic3D |
|---|---|---|---|---|
| **Database** | `wedding-db` | **Winglove** | `5433:5432` | DB riêng: `kinetic3d_db` & `kinetic3d_umami` |
| **Object Storage** | `wedding-minio` | **Winglove** | `9010:9000` (API) / `9011` | Bucket riêng: `kinetic3d-assets` (Public) |
| **Frontend WebUI** | `kinetic3d-frontend` | Kinetic3D | `3003:3000` | Next.js 15 App Router |
| **Backend WebAPI** | `kinetic3d-backend` | Kinetic3D | `5099:8080` | ASP.NET Core 8 WebAPI |
| **Search Engine** | `kinetic3d-meilisearch` | Kinetic3D | `7700:7700` | Meilisearch v1.6 |
| **Analytics** | `kinetic3d-umami` | Kinetic3D | `8088:3000` | Umami Analytics |
| **Cloudflare Tunnel** | `wedding-tunnel` | **Winglove** | - | Đang chạy cùng mạng `online-wedding-invitations_default` |

---

## 2. Các Bước Đưa Lên Internet Qua Cloudflare Tunnel Của Winglove

Vì container `wedding-tunnel` hiện đang chạy cùng mạng Docker `online-wedding-invitations_default` với Kinetic3D, bạn chỉ cần thực hiện 1 bước đơn giản trên Cloudflare Dashboard:

1. Đăng nhập [Cloudflare Zero Trust Dashboard](https://one.dash.cloudflare.com/).
2. Vào **Networks** ➔ **Tunnels** ➔ Chọn Tunnel hiện tại của bạn (`wedding-tunnel`) ➔ Bấm **Configure**.
3. Chọn tab **Public Hostname** ➔ Bấm **Add a public hostname**:
   - **Subdomain**: `kinetic` (hoặc tên miền bạn chọn, ví dụ `kinetic.phukhuong.io.vn`)
   - **Domain**: `phukhuong.io.vn`
   - **Type**: `HTTP`
   - **URL**: `kinetic3d-frontend:3000` *(hoặc `localhost:3003`)*
4. Bấm **Save hostname**.

> [!TIP]
> MinIO Media domain `https://wingloveminio.phukhuong.io.vn` đã có sẵn trên tunnel này và trỏ vào `wedding-minio:9000`. Bucket `kinetic3d-assets` đã được tạo và phân quyền public, nên ảnh/mô hình 3D upload lên MinIO sẽ được truy cập trực tiếp qua domain này mà không cần tạo thêm tunnel hostname nào khác!

---

## 3. Cấu Hình Google OAuth & Casso

- **Google Cloud Console** (OAuth Client ID):
  - Authorized JavaScript Origins:
    - `http://localhost:3003`
    - `https://kinetic.phukhuong.io.vn`
  - Authorized Redirect URIs:
    - `https://kinetic.phukhuong.io.vn`
    - `https://kinetic.phukhuong.io.vn/api/auth/callback/google`
- **Casso.vn Webhook**:
  - URL: `https://kinetic.phukhuong.io.vn/api/payments/casso-webhook`
  - Secure-Token: Trùng với `CASSO_WEBHOOK_SECRET` trong file `.env`.
