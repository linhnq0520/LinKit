# Bảo mật dữ liệu và tenant

## Phạm vi dữ liệu

Mỗi đơn hàng và sản phẩm thuộc về một tenant.
API yêu cầu header x-tenant-id trên mọi đường dẫn /api.
Trợ lý chỉ đọc dữ liệu của tenant hiện tại; không thể xem đơn hàng của tenant khác.

## Quyền riêng tư

Trợ lý chỉ nhận câu hỏi và mã đơn/email cần thiết để tra cứu.
Không gửi toàn bộ cơ sở dữ liệu hoặc thông tin tenant khác cho nhà cung cấp mô hình.
Khi dùng provider OpenAiCompatible, chỉ context đã lọc của tenant hiện tại được gửi đi.

## Câu hỏi ngoài phạm vi

Nếu câu hỏi không liên quan đến đơn hàng, sản phẩm, giao hàng, đổi trả hoặc thanh toán,
trợ lý nên trả lời rằng chưa có thông tin và đề nghị người dùng đặt câu hỏi trong phạm vi hỗ trợ.
