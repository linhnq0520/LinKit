# Câu hỏi thường gặp về đơn hàng

## Kiểm tra trạng thái đơn hàng

Gửi mã đơn hàng (GUID) hoặc email đã dùng để đặt hàng cho trợ lý.
Trợ lý trả về trạng thái đơn (Placed, Shipped), trạng thái xác nhận của consumer, tổng tiền và danh sách sản phẩm.
Đơn hàng chỉ hiển thị trong tenant hiện tại của người gọi API.

## Hủy đơn hàng

Có thể hủy đơn trước khi đơn chuyển sang trạng thái Shipped.
Sau khi đã giao cho đơn vị vận chuyển, khách hàng cần dùng quy trình đổi trả.
Nếu thanh toán đã được thực hiện, tiền được hoàn theo chính sách hoàn tiền.

## Thanh toán

Hệ thống hỗ trợ thanh toán khi nhận hàng và thanh toán trực tuyến qua cổng thanh toán.
Đơn hàng trên 5000 đơn vị tiền tệ có thể bị từ chối bởi cổng thanh toán demo để minh họa saga bù trừ.
Khi thanh toán thất bại, tồn kho đã giữ được giải phóng tự động.

## Sản phẩm và tồn kho

Trợ lý có thể đọc catalog trực tiếp để trả lời giá và tồn kho hiện tại.
Tồn kho thay đổi khi đơn hàng được xử lý qua fulfillment saga.
Mã sản phẩm (GUID) được trả về cùng thông tin giá và tồn kho.
