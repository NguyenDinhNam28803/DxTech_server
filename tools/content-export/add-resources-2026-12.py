#!/usr/bin/env python3
"""Bổ sung dữ liệu mục Tài Nguyên (03/12/2026) vào content-seed.json.

Chỉ THÊM bài có slug chưa có trong file (chạy lại không nhân đôi). Seeder phía server cũng chỉ thêm bài còn thiếu,
nên trên production chỉ cần chạy lại `--seed-content` sau khi deploy: bài cũ (và sửa đổi của biên tập viên) giữ nguyên.

Quy ước khối mà client (src/stores/content.ts) đọc:
  - Sách:     đoạn "Tác giả: X · N trang" + đoạn mô tả + nút CTA (link tra cứu).
  - Download: đoạn mô tả + đoạn "Định dạng: …" + nút CTA (link nguồn chính thức). DXTechs KHÔNG lưu lại file của bên khác.
  - Thuật ngữ: đoạn đầu = tên đầy đủ, đoạn sau = giải thích.
  - Tin tức (Góc nhìn): bài viết đầy đủ bằng khối heading/paragraph/list/callout/faq.

Số trang sách là số trang của bản tiếng Anh phổ biến gần nhất, làm tròn ("~") vì khác nhau theo lần in.
Chạy:  python3 tools/content-export/add-resources-2026-12.py
"""
import json
import pathlib
import urllib.parse

SEED = pathlib.Path(__file__).resolve().parents[2] / "server/Modules/Content/Seeding/content-seed.json"
IMG = "https://images.unsplash.com/{}?auto=format&fit=crop&w=1000&q=80"  # chỉ dùng ảnh đã có trong seed


def p(text):
    return {"type": "paragraph", "spans": [{"text": text}]}


def with_ids(blocks):
    return [{"id": f"b{i}", **b} for i, b in enumerate(blocks, 1)]


def post(post_type, slug, title, excerpt, label, blocks, topic=None, sort=0, **extra):
    return {
        "postType": post_type, "topicKey": topic, "parentSlug": None, "slug": slug, "title": title,
        "excerpt": excerpt, "label": label, "keyPoints": extra.pop("keyPoints", []), "sortOrder": sort,
        **extra, "blocks": with_ids(blocks),
    }


# ───────────────────────────── Sách ─────────────────────────────
BOOKS = [
    ("the-pragmatic-programmer", "The Pragmatic Programmer (20th Anniversary Edition)", "David Thomas, Andrew Hunt", "~350",
     "Lập trình chuyên nghiệp",
     "Những thói quen nghề nghiệp của lập trình viên giỏi: DRY, tính trực giao, tự động hoá, kiểm thử và chịu trách nhiệm với mã nguồn mình viết."),
    ("refactoring-improving-the-design-of-existing-code", "Refactoring: Improving the Design of Existing Code", "Martin Fowler", "~450",
     "Lập trình chuyên nghiệp",
     "Danh mục kỹ thuật tái cấu trúc mã an toàn theo từng bước nhỏ, kèm cách nhận biết \"mùi mã\" và giữ hệ thống chạy đúng trong lúc sửa."),
    ("clean-architecture", "Clean Architecture", "Robert C. Martin", "~430", "Kiến trúc & Kỹ thuật",
     "Nguyên tắc tách tầng, hướng phụ thuộc và ranh giới module để phần mềm dễ thay đổi khi nghiệp vụ và công nghệ thay đổi."),
    ("domain-driven-design", "Domain-Driven Design: Tackling Complexity in the Heart of Software", "Eric Evans", "~560",
     "Kiến trúc & Kỹ thuật",
     "Mô hình hoá nghiệp vụ phức tạp bằng ngôn ngữ chung, bounded context và aggregate — nền tảng của nhiều kiến trúc modular hiện nay."),
    ("fundamentals-of-software-architecture", "Fundamentals of Software Architecture", "Mark Richards, Neal Ford", "~430",
     "Kiến trúc & Kỹ thuật",
     "Tổng quan các kiểu kiến trúc (layered, modular monolith, microservices, event-driven…) và cách cân nhắc đánh đổi khi chọn."),
    ("building-microservices", "Building Microservices (2nd Edition)", "Sam Newman", "~600", "Kiến trúc & Kỹ thuật",
     "Khi nào nên và không nên tách microservice, cách chia ranh giới dịch vụ, triển khai, giám sát và chuyển đổi dần từ monolith."),
    ("accelerate", "Accelerate: The Science of Lean Software and DevOps", "Nicole Forsgren, Jez Humble, Gene Kim", "~290",
     "Vận hành & DevOps",
     "Kết quả nghiên cứu nhiều năm về hiệu quả đội phần mềm và bốn chỉ số DORA: tần suất triển khai, thời gian đưa thay đổi lên, tỉ lệ lỗi và thời gian khôi phục."),
    ("the-phoenix-project", "The Phoenix Project", "Gene Kim, Kevin Behr, George Spafford", "~430", "Vận hành & DevOps",
     "Tiểu thuyết về một dự án CNTT bên bờ thất bại, giải thích tư duy DevOps và \"ba con đường\" qua câu chuyện dễ đọc."),
    ("team-topologies", "Team Topologies", "Matthew Skelton, Manuel Pais", "~240", "Vận hành & DevOps",
     "Cách tổ chức đội ngũ theo luồng giá trị, giảm tải nhận thức và thiết kế cách các đội tương tác với nhau."),
    ("dont-make-me-think-revisited", "Don't Make Me Think, Revisited", "Steve Krug", "~220", "Thiết kế & Trải nghiệm",
     "Sách nhập môn về khả năng sử dụng web và di động: thiết kế để người dùng không phải suy nghĩ, kèm cách tự kiểm thử với người dùng thật."),
    ("hooked-how-to-build-habit-forming-products", "Hooked: How to Build Habit-Forming Products", "Nir Eyal", "~250",
     "Quản trị sản phẩm",
     "Mô hình bốn bước (kích hoạt, hành động, phần thưởng, đầu tư) giải thích vì sao người dùng quay lại sản phẩm — và các giới hạn đạo đức khi áp dụng."),
    ("the-mythical-man-month", "The Mythical Man-Month", "Frederick P. Brooks Jr.", "~320", "Quản trị dự án",
     "Tác phẩm kinh điển về quản lý dự án phần mềm, nổi tiếng với nhận định thêm người vào dự án đang trễ sẽ làm nó trễ hơn."),
]


def book(i, slug, title, author, pages, label, detail):
    q = urllib.parse.quote_plus(f"{title.split(':')[0].split(' (')[0]} {author.split(',')[0]}")
    return post("resource", slug, title, detail, label,
                [p(f"Tác giả: {author} · {pages} trang"), p(detail),
                 {"type": "cta", "label": "Xem sách", "href": f"https://books.google.com/books?q={q}"}],
                topic="resource:tai-lieu/sach", sort=10 + i)


# ───────────────────────────── Download ─────────────────────────────
DOWNLOADS = [
    ("nist-cybersecurity-framework-2-0", "NIST Cybersecurity Framework (CSF) 2.0", "NIST",
     "Khung quản trị rủi ro an ninh mạng gồm 6 chức năng (Govern, Identify, Protect, Detect, Respond, Recover), có hướng dẫn nhanh dành cho doanh nghiệp nhỏ.",
     "PDF + Web · Tiếng Anh · Miễn phí", "https://www.nist.gov/cyberframework"),
    ("cis-critical-security-controls", "CIS Critical Security Controls v8.1", "Center for Internet Security",
     "Danh sách biện pháp bảo mật ưu tiên theo nhóm triển khai IG1–IG3; IG1 là mức \"vệ sinh an ninh mạng\" tối thiểu phù hợp doanh nghiệp nhỏ.",
     "PDF · Tiếng Anh · Miễn phí (cần đăng ký)", "https://www.cisecurity.org/controls"),
    ("owasp-asvs", "OWASP Application Security Verification Standard (ASVS)", "OWASP Foundation",
     "Bộ yêu cầu kiểm chứng bảo mật ứng dụng theo 3 cấp độ — dùng làm checklist khi thiết kế, review code và nghiệm thu phần mềm.",
     "PDF + Web · Tiếng Anh · Miễn phí",
     "https://owasp.org/www-project-application-security-verification-standard/"),
    ("owasp-cheat-sheet-series", "OWASP Cheat Sheet Series", "OWASP Foundation",
     "Hơn trăm bảng tra ngắn gọn cho từng chủ đề: xác thực, lưu mật khẩu, chống SQL injection, quản lý phiên, bảo mật API…",
     "Web · Tiếng Anh · Miễn phí", "https://cheatsheetseries.owasp.org/"),
    ("cisa-secure-by-design", "Secure by Design — Nguyên tắc cho nhà phát triển phần mềm", "CISA",
     "Bộ nguyên tắc và tài liệu hướng dẫn đưa bảo mật thành yêu cầu từ khâu thiết kế: mặc định an toàn, MFA, loại bỏ lớp lỗi phổ biến.",
     "PDF + Web · Tiếng Anh · Miễn phí", "https://www.cisa.gov/securebydesign"),
    ("aws-well-architected-framework", "AWS Well-Architected Framework", "Amazon Web Services",
     "Sáu trụ cột thiết kế hệ thống đám mây: vận hành, bảo mật, độ tin cậy, hiệu năng, chi phí và bền vững — có bản PDF tải về.",
     "PDF + Web · Tiếng Anh · Miễn phí",
     "https://docs.aws.amazon.com/wellarchitected/latest/framework/welcome.html"),
    ("azure-well-architected-framework", "Microsoft Azure Well-Architected Framework", "Microsoft",
     "Nguyên tắc và checklist thiết kế khối lượng công việc trên Azure theo năm trụ cột, kèm công cụ tự đánh giá.",
     "Web · Tiếng Anh · Miễn phí", "https://learn.microsoft.com/en-us/azure/well-architected/"),
    ("google-sre-books", "Bộ sách Site Reliability Engineering (đọc trực tuyến)", "Google",
     "Các sách về SRE của Google — Site Reliability Engineering, The Site Reliability Workbook, Building Secure & Reliable Systems — đọc miễn phí trên web.",
     "Web · Tiếng Anh · Miễn phí", "https://sre.google/books/"),
    ("the-twelve-factor-app", "The Twelve-Factor App", "Heroku / cộng đồng",
     "12 nguyên tắc xây dựng ứng dụng dạng dịch vụ dễ triển khai và mở rộng: cấu hình qua biến môi trường, tiến trình không trạng thái, log là luồng sự kiện…",
     "Web · Nhiều ngôn ngữ (có tiếng Việt) · Miễn phí", "https://12factor.net/"),
    ("pro-git-book", "Pro Git (bản 2)", "Scott Chacon, Ben Straub",
     "Sách đầy đủ về Git từ cơ bản đến nâng cao, phát hành theo giấy phép Creative Commons — tải PDF/EPUB miễn phí từ trang chính thức.",
     "PDF / EPUB / Web · Tiếng Anh · Miễn phí", "https://git-scm.com/book/en/v2"),
    ("microsoft-product-terms", "Microsoft Product Terms — Điều khoản cấp phép sản phẩm", "Microsoft",
     "Nguồn chính thức về quyền sử dụng của từng sản phẩm Microsoft theo chương trình cấp phép (CSP, Volume Licensing…). Nên tra trước khi mua cho doanh nghiệp.",
     "Web · Tiếng Anh · Miễn phí", "https://www.microsoft.com/licensing/terms/"),
    ("luat-bao-ve-du-lieu-ca-nhan-2025", "Luật Bảo vệ dữ liệu cá nhân số 91/2025/QH15", "Cổng TTĐT Chính phủ",
     "Toàn văn luật có hiệu lực từ 01/01/2026, quy định quyền của chủ thể dữ liệu và nghĩa vụ của tổ chức thu thập, xử lý dữ liệu cá nhân.",
     "PDF · Tiếng Việt · Văn bản pháp luật", "https://chinhphu.vn/?pageid=27160&docid=214590&classid=1&typegroupid=3"),
    ("nghi-dinh-356-2025-nd-cp", "Nghị định 356/2025/NĐ-CP hướng dẫn Luật Bảo vệ dữ liệu cá nhân", "Cổng TTĐT Chính phủ",
     "Quy định chi tiết và biện pháp thi hành Luật Bảo vệ dữ liệu cá nhân, có hiệu lực từ 01/01/2026.",
     "PDF · Tiếng Việt · Văn bản pháp luật", "https://vanban.chinhphu.vn/?pageid=27160&docid=216387"),
]


def download(i, slug, title, label, detail, fmt, href):
    return post("resource", slug, title, detail, label,
                [p(detail), p(f"Định dạng: {fmt}"), {"type": "cta", "label": "Mở tài liệu", "href": href}],
                topic="resource:tai-lieu/download", sort=10 + i)


# ───────────────────────────── Thuật ngữ ─────────────────────────────
GLOSSARY = [
    # Bản quyền phần mềm — sát với sản phẩm DXTechs bán
    ("eula", "EULA", "End-User License Agreement", "Bản quyền phần mềm",
     "Thoả thuận cấp phép giữa nhà phát hành và người dùng cuối, quy định được cài trên bao nhiêu thiết bị, được chuyển nhượng hay không và các giới hạn sử dụng."),
    ("retail-license", "Retail", "Giấy phép bán lẻ (Full Packaged Product)", "Bản quyền phần mềm",
     "Giấy phép mua lẻ cho cá nhân/doanh nghiệp nhỏ; với nhiều sản phẩm (như Windows) có thể chuyển sang máy khác sau khi gỡ khỏi máy cũ, tuỳ điều khoản của nhà phát hành."),
    ("oem-license", "OEM", "Original Equipment Manufacturer", "Bản quyền phần mềm",
     "Giấy phép cài sẵn kèm máy mới của nhà sản xuất; thường gắn với phần cứng của máy đó và không chuyển được sang máy khác."),
    ("volume-licensing", "Volume Licensing", "Cấp phép số lượng lớn", "Bản quyền phần mềm",
     "Chương trình mua nhiều giấy phép cho tổ chức với một hợp đồng chung, quản lý tập trung; điều khoản cụ thể nằm trong tài liệu Product Terms của nhà phát hành."),
    ("csp", "CSP", "Cloud Solution Provider", "Bản quyền phần mềm",
     "Chương trình của Microsoft cho phép đối tác bán và quản lý thuê bao dịch vụ đám mây (Microsoft 365, Azure…) cho khách hàng, thanh toán theo tháng hoặc năm."),
    ("subscription-license", "Subscription", "Giấy phép thuê bao", "Bản quyền phần mềm",
     "Trả phí theo kỳ (tháng/năm) để dùng phần mềm và nhận cập nhật; ngừng gia hạn thì mất quyền sử dụng hoặc chuyển về chế độ hạn chế."),
    ("perpetual-license", "Perpetual License", "Giấy phép vĩnh viễn", "Bản quyền phần mềm",
     "Mua một lần, dùng phiên bản đã mua không thời hạn; thường không gồm nâng cấp lên phiên bản lớn tiếp theo."),
    ("product-key", "Product Key", "Mã sản phẩm / mã kích hoạt", "Bản quyền phần mềm",
     "Chuỗi ký tự dùng để kích hoạt giấy phép. Cần giữ bí mật như mật khẩu: người khác dùng mã của bạn có thể làm mã bị khoá."),
    ("esd", "ESD", "Electronic Software Delivery", "Bản quyền phần mềm",
     "Hình thức giao phần mềm và mã kích hoạt qua kênh điện tử (email, tài khoản) thay vì hộp đĩa vật lý."),
    ("kms-mak", "KMS / MAK", "Key Management Service / Multiple Activation Key", "Bản quyền phần mềm",
     "Hai cơ chế kích hoạt cho tổ chức dùng Volume Licensing của Microsoft: KMS kích hoạt qua máy chủ nội bộ, MAK kích hoạt trực tiếp với Microsoft theo số lượt cho phép."),
    ("digital-license", "Digital License", "Giấy phép số", "Bản quyền phần mềm",
     "Quyền kích hoạt được lưu gắn với phần cứng hoặc tài khoản (ví dụ tài khoản Microsoft), cài lại máy không cần nhập lại mã."),
    ("end-of-support", "End of Support", "Kết thúc hỗ trợ", "Bản quyền phần mềm",
     "Thời điểm nhà phát hành ngừng cung cấp bản vá bảo mật và hỗ trợ kỹ thuật cho một phiên bản. Phần mềm vẫn chạy nhưng rủi ro bảo mật tăng dần."),
    # Bảo mật
    ("mfa", "MFA", "Multi-Factor Authentication", "Bảo mật",
     "Xác thực nhiều lớp: ngoài mật khẩu cần thêm yếu tố khác như mã từ ứng dụng, khoá bảo mật hoặc sinh trắc học."),
    ("passkey", "Passkey", "Khoá đăng nhập không mật khẩu (FIDO2/WebAuthn)", "Bảo mật",
     "Cặp khoá mật mã lưu trên thiết bị thay cho mật khẩu; chống lừa đảo (phishing) tốt vì khoá chỉ dùng được với đúng trang web đã đăng ký."),
    ("phishing", "Phishing", "Tấn công giả mạo", "Bảo mật",
     "Lừa người dùng bấm liên kết, nhập mật khẩu hoặc chuyển tiền qua email, tin nhắn, trang web giả mạo tổ chức uy tín."),
    ("ransomware", "Ransomware", "Mã độc tống tiền", "Bảo mật",
     "Mã độc mã hoá dữ liệu rồi đòi tiền chuộc. Biện pháp hiệu quả nhất là sao lưu tách biệt, cập nhật phần mềm và hạn chế quyền quản trị."),
    ("zero-trust", "Zero Trust", "Mô hình không tin cậy mặc định", "Bảo mật",
     "Nguyên tắc luôn xác minh danh tính, thiết bị và quyền cho mỗi truy cập, kể cả từ bên trong mạng nội bộ."),
    ("waf", "WAF", "Web Application Firewall", "Bảo mật",
     "Tường lửa ứng dụng web, lọc các yêu cầu HTTP độc hại như SQL injection hay XSS trước khi chúng đến ứng dụng."),
    ("ddos", "DDoS", "Distributed Denial of Service", "Bảo mật",
     "Tấn công từ chối dịch vụ phân tán: làm quá tải máy chủ bằng lưu lượng từ rất nhiều nguồn khiến người dùng thật không truy cập được."),
    ("edr", "EDR", "Endpoint Detection and Response", "Bảo mật",
     "Giải pháp giám sát hành vi trên máy trạm/máy chủ để phát hiện và xử lý tấn công, mạnh hơn diệt virus dựa trên chữ ký."),
    ("encryption-at-rest", "Encryption at Rest", "Mã hoá dữ liệu lưu trữ", "Bảo mật",
     "Mã hoá dữ liệu khi nằm trên ổ đĩa hoặc trong cơ sở dữ liệu, để mất ổ đĩa hay bản sao lưu cũng không đọc được nội dung."),
    ("vpn", "VPN", "Virtual Private Network", "Bảo mật",
     "Mạng riêng ảo tạo kênh mã hoá giữa thiết bị và mạng đích, thường dùng để nhân viên truy cập hệ thống nội bộ từ xa."),
    ("backup-3-2-1", "3-2-1 Backup", "Quy tắc sao lưu 3-2-1", "Bảo mật",
     "Giữ 3 bản dữ liệu, trên 2 loại phương tiện khác nhau, trong đó 1 bản ở ngoài văn phòng/hạ tầng chính."),
    # Hạ tầng
    ("iaas", "IaaS", "Infrastructure as a Service", "Hạ tầng",
     "Thuê hạ tầng (máy ảo, mạng, lưu trữ) theo nhu cầu; doanh nghiệp tự quản lý hệ điều hành và ứng dụng."),
    ("vps", "VPS", "Virtual Private Server", "Hạ tầng",
     "Máy chủ ảo riêng chia từ một máy chủ vật lý, có tài nguyên và quyền quản trị riêng, chi phí thấp hơn máy chủ riêng."),
    ("dns", "DNS", "Domain Name System", "Hạ tầng",
     "Hệ thống phân giải tên miền thành địa chỉ IP; cấu hình DNS sai làm website hoặc email ngừng hoạt động."),
    ("load-balancer", "Load Balancer", "Bộ cân bằng tải", "Hạ tầng",
     "Phân phối yêu cầu đến nhiều máy chủ để tăng khả năng chịu tải và tránh một điểm lỗi duy nhất."),
    ("object-storage", "Object Storage", "Lưu trữ đối tượng", "Hạ tầng",
     "Lưu tệp dưới dạng đối tượng kèm metadata qua API (kiểu S3), phù hợp ảnh, video, bản sao lưu với dung lượng gần như không giới hạn."),
    ("sla", "SLA", "Service Level Agreement", "Hạ tầng",
     "Cam kết mức dịch vụ giữa nhà cung cấp và khách hàng, ví dụ thời gian hoạt động 99,9%/tháng và mức bồi hoàn khi không đạt."),
    ("rto-rpo", "RTO / RPO", "Recovery Time Objective / Recovery Point Objective", "Hạ tầng",
     "RTO: thời gian tối đa được phép để khôi phục dịch vụ. RPO: lượng dữ liệu tối đa chấp nhận mất, tính theo thời gian kể từ bản sao lưu gần nhất."),
    # DevOps
    ("iac", "IaC", "Infrastructure as Code", "DevOps",
     "Mô tả hạ tầng bằng mã (Terraform, Bicep…) để tạo, thay đổi và tái tạo môi trường một cách lặp lại và kiểm soát phiên bản được."),
    ("observability", "Observability", "Khả năng quan sát hệ thống", "DevOps",
     "Hiểu trạng thái bên trong hệ thống qua log, metric và trace để phát hiện và chẩn đoán sự cố nhanh."),
    ("blue-green-deployment", "Blue-Green Deployment", "Triển khai xanh-lam", "DevOps",
     "Chạy song song hai môi trường; chuyển lưu lượng sang bản mới khi đã sẵn sàng và có thể quay lại bản cũ ngay nếu lỗi."),
    ("git", "Git", "Hệ thống quản lý phiên bản phân tán", "DevOps",
     "Công cụ theo dõi lịch sử thay đổi mã nguồn, hỗ trợ nhiều người làm việc song song qua nhánh (branch) và hợp nhất (merge)."),
    # Phần mềm
    ("rest-api", "REST", "Representational State Transfer", "Phần mềm",
     "Phong cách thiết kế API dựa trên HTTP, tài nguyên được định danh bằng URL và thao tác qua các phương thức GET, POST, PUT, DELETE."),
    ("webhook", "Webhook", "Lời gọi ngược qua HTTP", "Phần mềm",
     "Hệ thống A tự gửi yêu cầu HTTP đến hệ thống B khi có sự kiện (ví dụ ngân hàng báo có tiền về), thay vì B phải hỏi liên tục."),
    ("microservices", "Microservices", "Kiến trúc vi dịch vụ", "Phần mềm",
     "Chia ứng dụng thành nhiều dịch vụ nhỏ triển khai độc lập; linh hoạt khi đội lớn nhưng tăng độ phức tạp vận hành."),
    ("modular-monolith", "Modular Monolith", "Khối nguyên khối chia module", "Phần mềm",
     "Một ứng dụng triển khai duy nhất nhưng chia module có ranh giới rõ ràng; đơn giản vận hành và dễ tách dịch vụ về sau."),
    ("orm", "ORM", "Object-Relational Mapping", "Phần mềm",
     "Lớp ánh xạ giữa đối tượng trong code và bảng cơ sở dữ liệu (Entity Framework, Prisma…), giảm viết SQL thủ công."),
    ("sso", "SSO", "Single Sign-On", "Phần mềm",
     "Đăng nhập một lần để dùng nhiều ứng dụng, giúp quản lý tài khoản tập trung và thu hồi quyền nhanh khi nhân viên nghỉ việc."),
    # AI & Dữ liệu
    ("llm", "LLM", "Large Language Model", "AI & Dữ liệu",
     "Mô hình ngôn ngữ lớn được huấn luyện trên lượng văn bản khổng lồ, có thể trả lời, tóm tắt, viết và suy luận bằng ngôn ngữ tự nhiên."),
    ("rag", "RAG", "Retrieval-Augmented Generation", "AI & Dữ liệu",
     "Kỹ thuật tìm tài liệu liên quan trong kho dữ liệu của doanh nghiệp rồi đưa cho mô hình AI làm căn cứ trả lời, giảm việc AI tự bịa."),
    ("prompt-injection", "Prompt Injection", "Tấn công chèn lệnh vào AI", "AI & Dữ liệu",
     "Nội dung độc hại cố tình đưa chỉ dẫn vào dữ liệu đầu vào để khiến trợ lý AI làm sai ý chủ sở hữu, ví dụ tiết lộ thông tin."),
    ("data-warehouse", "Data Warehouse", "Kho dữ liệu", "AI & Dữ liệu",
     "Cơ sở dữ liệu tổng hợp từ nhiều hệ thống, tổ chức cho mục đích báo cáo và phân tích thay vì giao dịch hằng ngày."),
    ("etl", "ETL", "Extract, Transform, Load", "AI & Dữ liệu",
     "Quy trình trích xuất dữ liệu từ nguồn, làm sạch/biến đổi rồi nạp vào kho dữ liệu để phân tích."),
    ("personal-data", "Dữ liệu cá nhân", "Personal Data", "AI & Dữ liệu",
     "Thông tin gắn với hoặc giúp xác định một người cụ thể. Ở Việt Nam việc thu thập, xử lý chịu điều chỉnh của Luật Bảo vệ dữ liệu cá nhân 2025."),
    # Doanh nghiệp / Website
    ("hrm", "HRM", "Human Resource Management", "Doanh nghiệp",
     "Phần mềm quản trị nhân sự: hồ sơ, chấm công, tính lương, đánh giá và tuyển dụng."),
    ("pos", "POS", "Point of Sale", "Doanh nghiệp",
     "Hệ thống bán hàng tại quầy: tính tiền, in hoá đơn, quản lý tồn kho và doanh thu theo ca."),
    ("e-invoice", "Hoá đơn điện tử", "E-invoice", "Doanh nghiệp",
     "Hoá đơn lập, gửi và lưu trữ bằng phương tiện điện tử theo quy định của cơ quan thuế, thay thế hoá đơn giấy."),
    ("core-web-vitals", "Core Web Vitals", "Chỉ số trải nghiệm trang cốt lõi", "Website",
     "Bộ chỉ số của Google đo tốc độ tải (LCP), độ phản hồi (INP) và độ ổn định bố cục (CLS) của trang web."),
    ("responsive-design", "Responsive Design", "Thiết kế đáp ứng", "Website",
     "Giao diện tự điều chỉnh bố cục theo kích thước màn hình, hiển thị tốt trên điện thoại, máy tính bảng và máy tính."),
]


def term(i, slug, t, full, cat, desc):
    return post("glossary", slug, t, desc, cat, [p(full), p(desc)], sort=20 + i)


# ───────────────────────────── Góc nhìn: tin tức ─────────────────────────────
def h(text, level=2):
    return {"type": "heading", "level": level, "text": text}


def ul(*items):
    return {"type": "list", "ordered": False, "items": [[{"text": t}] for t in items]}


def ol(*items):
    return {"type": "list", "ordered": True, "items": [[{"text": t}] for t in items]}


def note(text, tone="info"):
    return {"type": "callout", "tone": tone, "spans": [{"text": text}]}


def faq(q, a):
    return {"type": "faq", "question": q, "answer": [{"text": a}]}


NEWS = [
    dict(
        slug="phan-biet-giay-phep-retail-oem-volume", label="HƯỚNG DẪN", date="2026-11-10T09:00:00+07:00",
        img="photo-1516321318423-f06f85e504b3", alt="Người dùng làm việc trên máy tính xách tay",
        title="Retail, OEM hay Volume: chọn loại giấy phép phần mềm nào cho đúng?",
        excerpt="Cùng một phần mềm nhưng có nhiều loại giấy phép với quyền sử dụng khác nhau. Hiểu đúng giúp bạn không mua thừa, không mua sai và tránh rủi ro khi kiểm tra bản quyền.",
        keyPoints=["Retail: mua lẻ, thường chuyển được sang máy khác",
                   "OEM: gắn với máy mới, không chuyển được",
                   "Volume/CSP: dành cho tổ chức, quản lý tập trung"],
        blocks=[
            p("Khi mua Windows, Office hay phần mềm diệt virus, bạn sẽ gặp các cụm từ Retail, OEM, Volume hoặc thuê bao. Đây không chỉ là khác biệt về giá: mỗi loại đi kèm quyền sử dụng riêng, ghi trong điều khoản cấp phép (EULA hoặc Product Terms) của nhà phát hành."),
            h("Giấy phép Retail (bán lẻ)"),
            p("Dành cho cá nhân và doanh nghiệp nhỏ mua lẻ từng bản. Với nhiều sản phẩm, giấy phép Retail có thể chuyển sang máy khác sau khi gỡ khỏi máy cũ — phù hợp khi bạn thay máy thường xuyên."),
            h("Giấy phép OEM"),
            p("Được cài sẵn khi bạn mua máy mới từ nhà sản xuất. Giấy phép gắn với chính chiếc máy đó: thay bo mạch chủ hoặc chuyển sang máy khác thường làm mất quyền kích hoạt. OEM rẻ hơn nhưng kém linh hoạt."),
            h("Volume Licensing và CSP (cho tổ chức)"),
            p("Doanh nghiệp cần nhiều giấy phép nên mua qua chương trình cấp phép số lượng lớn hoặc thuê bao qua đối tác CSP. Ưu điểm lớn nhất là quản lý tập trung: thêm, bớt người dùng, gán lại giấy phép khi nhân viên nghỉ việc và có chứng từ rõ ràng khi bị kiểm tra bản quyền."),
            h("Chọn thế nào?"),
            ul("Một vài máy, ít thay đổi: Retail hoặc OEM đi kèm máy.",
               "Từ khoảng 5 người dùng trở lên, nhân sự biến động: thuê bao quản lý tập trung (ví dụ Microsoft 365 qua CSP).",
               "Phần mềm chuyên ngành đắt tiền dùng lâu dài: cân nhắc giấy phép vĩnh viễn nếu nhà phát hành còn bán."),
            note("Quyền chuyển nhượng, số thiết bị và thời hạn khác nhau theo từng sản phẩm và từng thời điểm. Luôn đối chiếu điều khoản chính thức của nhà phát hành — DXTechs ghi rõ loại giấy phép trên trang từng sản phẩm."),
            faq("Key Retail mua rẻ bất thường trên mạng có dùng được không?",
                "Có thể kích hoạt được lúc đầu nhưng dễ bị nhà phát hành thu hồi nếu mã được bán lại trái phép hoặc vốn là mã dành cho tổ chức. Hãy mua từ đơn vị có hoá đơn và chính sách hỗ trợ rõ ràng."),
        ]),
    dict(
        slug="thue-bao-hay-mua-vinh-vien", label="GIẢI PHÁP", date="2026-11-14T09:00:00+07:00",
        img="photo-1460925895917-afdab827c52f", alt="Bảng số liệu phân tích trên màn hình",
        title="Thuê bao hay mua vĩnh viễn: cách tính tổng chi phí phần mềm trong 3 năm",
        excerpt="So sánh giá mua ban đầu là chưa đủ. Bài viết hướng dẫn cách tính tổng chi phí sở hữu (TCO) trong 3 năm để chọn giữa thuê bao và giấy phép vĩnh viễn.",
        keyPoints=["Tính đủ chi phí trong cả vòng đời, không chỉ giá mua",
                   "Thuê bao gồm cập nhật và dịch vụ đi kèm",
                   "Vĩnh viễn phù hợp khi phiên bản ổn định, ít cần tính năng mới"],
        blocks=[
            p("Nhiều doanh nghiệp chọn giấy phép vĩnh viễn vì \"trả một lần là xong\". Thực tế, chi phí phần mềm còn gồm nâng cấp, hỗ trợ, thời gian quản trị và rủi ro dùng phiên bản hết hỗ trợ. Cách công bằng nhất là so sánh tổng chi phí trong cùng một khoảng thời gian — thường là 3 năm."),
            h("Công thức đơn giản"),
            ol("Thuê bao: giá mỗi người dùng/năm × số người dùng × 3 năm.",
               "Vĩnh viễn: giá mua × số người dùng + chi phí nâng cấp hoặc hỗ trợ (nếu có) trong 3 năm.",
               "Cộng thêm cho cả hai: thời gian cài đặt, quản trị và rủi ro (ví dụ phải mua lại khi phiên bản hết hỗ trợ)."),
            h("Những thứ thuê bao thường đã bao gồm"),
            ul("Cập nhật tính năng và bản vá bảo mật liên tục.",
               "Dịch vụ đám mây đi kèm như email, lưu trữ trực tuyến, họp trực tuyến.",
               "Dùng trên nhiều thiết bị cho mỗi người dùng (tuỳ gói).",
               "Dễ tăng giảm số lượng theo nhân sự."),
            h("Khi nào vĩnh viễn hợp lý hơn?"),
            ul("Máy tính chuyên dụng, không kết nối Internet thường xuyên.",
               "Công việc ổn định, không cần tính năng mới trong nhiều năm.",
               "Ngân sách cần chi một lần (dự án, tài trợ) thay vì chi định kỳ."),
            note("Hãy kiểm tra ngày kết thúc hỗ trợ của phiên bản vĩnh viễn trước khi mua. Một phiên bản sắp hết hỗ trợ có thể buộc bạn phải mua lại sớm hơn dự tính.", "warn"),
            p("Nếu cần, đội ngũ DXTechs có thể lập bảng so sánh chi phí 3 năm theo đúng số người dùng và nhu cầu của doanh nghiệp bạn."),
        ]),
    dict(
        slug="quy-tac-sao-luu-3-2-1", label="BẢO MẬT", date="2026-11-18T09:00:00+07:00",
        img="photo-1451187580459-43490279c0fa", alt="Trái Đất nhìn từ không gian với ánh đèn thành phố",
        title="Quy tắc sao lưu 3-2-1: lá chắn cuối cùng trước mã độc tống tiền",
        excerpt="Phần cứng hỏng, xoá nhầm hay ransomware đều có thể xoá sạch dữ liệu trong vài phút. Quy tắc 3-2-1 là cách đơn giản và hiệu quả nhất để luôn có đường lùi.",
        keyPoints=["3 bản dữ liệu, 2 loại phương tiện, 1 bản ở nơi khác",
                   "Bản sao lưu phải tách khỏi tài khoản quản trị hằng ngày",
                   "Định kỳ thử khôi phục — sao lưu chưa thử là chưa có"],
        blocks=[
            p("Đồng bộ đám mây không phải sao lưu: nếu tệp bị mã hoá hoặc xoá, bản đồng bộ cũng thay đổi theo. Doanh nghiệp cần một quy trình sao lưu thật sự, và quy tắc 3-2-1 là điểm khởi đầu được ngành công nghệ dùng rộng rãi."),
            h("3-2-1 nghĩa là gì?"),
            ul("3 bản dữ liệu: bản đang dùng và ít nhất 2 bản sao lưu.",
               "2 loại phương tiện khác nhau: ví dụ ổ NAS trong văn phòng và lưu trữ đám mây.",
               "1 bản ở nơi khác: tách khỏi văn phòng hoặc hạ tầng chính, để cháy nổ, mất trộm hay tấn công không phá cả hai."),
            h("Bổ sung cho thời ransomware"),
            p("Mã độc tống tiền hiện đại thường tìm và xoá bản sao lưu trước khi mã hoá. Vì vậy nên có ít nhất một bản không thể sửa hoặc xoá trong một khoảng thời gian (immutable) hoặc ngắt kết nối khỏi mạng, và dùng tài khoản riêng chỉ để sao lưu, có bật xác thực nhiều lớp."),
            h("Xác định mức chấp nhận được"),
            p("Hai câu hỏi giúp chọn tần suất sao lưu: mất tối đa bao nhiêu giờ dữ liệu thì chấp nhận được (RPO), và cần khôi phục trong bao lâu (RTO). Kế toán cuối tháng có thể cần sao lưu mỗi giờ; thư mục tài liệu tham khảo có thể chỉ cần mỗi ngày."),
            h("Danh sách việc cần làm"),
            ol("Liệt kê dữ liệu quan trọng: kế toán, hợp đồng, dữ liệu khách hàng, mã nguồn.",
               "Chọn công cụ sao lưu tự động và nơi lưu thứ hai ngoài văn phòng.",
               "Bật mã hoá cho bản sao lưu và lưu khoá ở nơi an toàn.",
               "Mỗi quý thử khôi phục một thư mục hoặc một máy và ghi lại thời gian thực tế."),
            note("Sao lưu chỉ có giá trị khi khôi phục được. Hãy đặt lịch thử khôi phục định kỳ như một nghiệp vụ bắt buộc.", "warn"),
        ]),
    dict(
        slug="bat-xac-thuc-nhieu-lop-mfa", label="BẢO MẬT", date="2026-11-22T09:00:00+07:00",
        img="photo-1563013544-824ae1b704d3", alt="Thanh toán trực tuyến trên thiết bị di động",
        title="Bật xác thực nhiều lớp (MFA): bắt đầu từ tài khoản nào trước?",
        excerpt="Phần lớn vụ chiếm tài khoản bắt đầu từ mật khẩu bị lộ. MFA chặn được đa số các vụ đó — đây là thứ tự ưu tiên để triển khai trong doanh nghiệp nhỏ.",
        keyPoints=["Ưu tiên email, quản trị và tài chính",
                   "Ứng dụng xác thực hoặc passkey an toàn hơn SMS",
                   "Lưu mã khôi phục ở nơi an toàn"],
        blocks=[
            p("Mật khẩu có thể bị lộ qua trang giả mạo, mã độc hoặc rò rỉ từ dịch vụ khác. Xác thực nhiều lớp (MFA) yêu cầu thêm một yếu tố mà kẻ tấn công khó có được, như mã trên điện thoại hoặc khoá bảo mật."),
            h("Thứ tự ưu tiên"),
            ol("Email công việc: nơi nhận liên kết đặt lại mật khẩu của mọi dịch vụ khác.",
               "Tài khoản quản trị: Microsoft 365/Google Workspace, nhà cung cấp tên miền, hosting, máy chủ.",
               "Ngân hàng, cổng thanh toán và phần mềm kế toán.",
               "Kho mã nguồn, công cụ quản lý dự án, mạng xã hội của thương hiệu."),
            h("Chọn loại yếu tố thứ hai"),
            ul("Passkey hoặc khoá bảo mật vật lý: chống trang giả mạo tốt nhất.",
               "Ứng dụng xác thực (mã 6 số hoặc xác nhận đăng nhập): cân bằng giữa an toàn và tiện lợi.",
               "SMS: tốt hơn không có, nhưng dễ bị tấn công chiếm SIM — chỉ dùng khi không có lựa chọn khác."),
            h("Tránh tự khoá mình"),
            p("Khi bật MFA, dịch vụ thường cung cấp mã khôi phục. Hãy in hoặc lưu trong trình quản lý mật khẩu, và với tài khoản quản trị nên có ít nhất hai người giữ quyền khôi phục."),
            note("Cảnh giác với \"MFA fatigue\": nếu điện thoại liên tục hiện yêu cầu đăng nhập mà bạn không thực hiện, đừng bấm chấp nhận — hãy đổi mật khẩu ngay.", "warn"),
            faq("Bật MFA có làm nhân viên phiền hơn không?",
                "Chỉ một chút lúc đăng nhập trên thiết bị mới. Đa số dịch vụ cho phép ghi nhớ thiết bị tin cậy, nên trong công việc hằng ngày gần như không thấy khác biệt."),
        ]),
    dict(
        slug="windows-10-het-ho-tro-doanh-nghiep-nen-lam-gi", label="CÔNG NGHỆ", date="2026-11-26T09:00:00+07:00",
        img="photo-1499750310107-5fef28a66643", alt="Bàn làm việc với máy tính xách tay",
        title="Windows 10 đã hết hỗ trợ: doanh nghiệp nên làm gì với các máy còn lại?",
        excerpt="Từ 14/10/2025, Windows 10 không còn nhận bản vá bảo mật miễn phí. Đây là các lựa chọn cho doanh nghiệp vẫn còn máy chạy Windows 10.",
        keyPoints=["Windows 10 hết hỗ trợ từ 14/10/2025",
                   "Máy đủ điều kiện: nâng cấp Windows 11",
                   "Máy chưa thể thay: đăng ký ESU có trả phí trong thời gian chuyển đổi"],
        blocks=[
            p("Microsoft đã kết thúc hỗ trợ Windows 10 vào ngày 14/10/2025. Máy vẫn chạy bình thường nhưng không còn nhận bản vá bảo mật, cập nhật tính năng hay hỗ trợ kỹ thuật — rủi ro tăng dần theo từng lỗ hổng mới được công bố."),
            h("Bước 1: Kiểm kê"),
            p("Lập danh sách máy còn chạy Windows 10, ghi cấu hình và dùng công cụ PC Health Check của Microsoft để biết máy nào đủ điều kiện lên Windows 11 (yêu cầu TPM 2.0, Secure Boot và CPU được hỗ trợ)."),
            h("Bước 2: Chọn hướng xử lý cho từng nhóm máy"),
            ul("Máy đủ điều kiện: nâng cấp lên Windows 11. Kiểm tra trước phần mềm chuyên ngành và máy in, máy quét.",
               "Máy không đủ điều kiện nhưng còn tốt: đăng ký chương trình Extended Security Updates (ESU) có trả phí để tiếp tục nhận bản vá bảo mật trong thời gian chuyển đổi. Với tổ chức, ESU kéo dài tối đa 3 năm sau ngày hết hỗ trợ.",
               "Máy cũ, hiệu năng thấp: lên kế hoạch thay mới — thường kinh tế hơn trả ESU nhiều năm."),
            h("Bước 3: Đừng quên Office"),
            p("Các phiên bản Office mua một lần cũng có lịch hỗ trợ riêng. Khi thay máy, nên rà lại giấy phép Office và cân nhắc chuyển sang Microsoft 365 nếu cần dùng trên nhiều thiết bị."),
            note("ESU chỉ là giải pháp tạm thời để có thêm thời gian chuyển đổi, không phải lựa chọn lâu dài.", "warn"),
            faq("Máy Windows 10 không cập nhật nữa có bị khoá không?",
                "Không. Máy vẫn hoạt động, nhưng mỗi lỗ hổng mới phát hiện sẽ không được vá, nên không nên dùng cho công việc có dữ liệu quan trọng hoặc truy cập ngân hàng."),
        ]),
    dict(
        slug="doanh-nghiep-nho-va-luat-bao-ve-du-lieu-ca-nhan", label="GIẢI PHÁP", date="2026-12-01T09:00:00+07:00",
        img="photo-1552664730-d307ca884978", alt="Nhóm làm việc trong văn phòng",
        title="Doanh nghiệp nhỏ cần chuẩn bị gì cho Luật Bảo vệ dữ liệu cá nhân 2025?",
        excerpt="Luật Bảo vệ dữ liệu cá nhân số 91/2025/QH15 có hiệu lực từ 01/01/2026. Danh sách việc cần làm cho doanh nghiệp nhỏ đang thu thập thông tin khách hàng qua website, form và phần mềm bán hàng.",
        keyPoints=["Luật 91/2025/QH15 và Nghị định 356/2025/NĐ-CP có hiệu lực 01/01/2026",
                   "Biết mình đang thu thập dữ liệu gì, để làm gì, lưu ở đâu",
                   "Thông báo, xin đồng ý rõ ràng và có quy trình xử lý yêu cầu của khách"],
        blocks=[
            p("Từ 01/01/2026, Luật Bảo vệ dữ liệu cá nhân số 91/2025/QH15 và Nghị định 356/2025/NĐ-CP hướng dẫn thi hành chính thức có hiệu lực. Gần như mọi doanh nghiệp đều xử lý dữ liệu cá nhân: họ tên, số điện thoại, email khách hàng, hồ sơ nhân viên, lịch sử mua hàng."),
            note("Bài viết mang tính tham khảo, không thay thế tư vấn pháp lý. Hãy đọc toàn văn luật và nghị định (đường dẫn ở mục Tài liệu › Download) hoặc hỏi luật sư cho trường hợp cụ thể."),
            h("1. Lập bản đồ dữ liệu"),
            p("Liệt kê bạn thu thập dữ liệu cá nhân ở đâu (form website, phần mềm bán hàng, Zalo, bảng tính), loại dữ liệu nào, để làm gì, ai được xem và lưu trong bao lâu. Đây là nền tảng cho mọi bước sau."),
            h("2. Thông báo và sự đồng ý"),
            p("Luật yêu cầu sự đồng ý của chủ thể dữ liệu phải tự nguyện và dựa trên việc họ biết rõ loại dữ liệu, mục đích xử lý. Trên form website, hãy nói rõ bạn dùng thông tin để làm gì, không đánh dấu sẵn ô đồng ý, và tách riêng đồng ý nhận quảng cáo."),
            h("3. Thu thập tối thiểu, lưu có thời hạn"),
            ul("Chỉ hỏi thông tin thật sự cần cho mục đích đã nêu.",
               "Đặt thời hạn lưu và xoá hoặc ẩn danh dữ liệu khi hết mục đích.",
               "Không dùng dữ liệu cho mục đích khác khi chưa thông báo."),
            h("4. Bảo vệ kỹ thuật"),
            ul("Phân quyền: nhân viên chỉ xem dữ liệu cần cho công việc.",
               "Bật xác thực nhiều lớp cho phần mềm chứa dữ liệu khách hàng.",
               "Mã hoá bản sao lưu, không gửi danh sách khách hàng qua kênh chat cá nhân."),
            h("5. Lưu ý khi dùng dịch vụ ở nước ngoài"),
            p("Lưu dữ liệu trên dịch vụ đám mây hoặc gửi cho công cụ AI đặt máy chủ ở nước ngoài có thể là chuyển dữ liệu cá nhân xuyên biên giới và phải tuân thủ quy định riêng. Mức phạt tối đa cho tổ chức vi phạm quy định chuyển dữ liệu xuyên biên giới có thể lên tới 5% doanh thu năm trước liền kề."),
            h("6. Quy trình xử lý yêu cầu và sự cố"),
            p("Chuẩn bị sẵn cách tiếp nhận khi khách yêu cầu xem, sửa, xoá dữ liệu hoặc rút lại sự đồng ý, và quy trình phản ứng khi xảy ra lộ lọt dữ liệu: ai chịu trách nhiệm, thông báo cho ai, trong bao lâu."),
            faq("Doanh nghiệp siêu nhỏ có phải tuân thủ không?",
                "Luật áp dụng cho tổ chức, cá nhân xử lý dữ liệu cá nhân tại Việt Nam; một số nghĩa vụ có thể được miễn hoặc giảm cho doanh nghiệp nhỏ, siêu nhỏ trong thời gian nhất định. Hãy tra cứu điều khoản cụ thể trong luật và nghị định hướng dẫn."),
        ]),
    dict(
        slug="cach-kiem-tra-windows-office-da-kich-hoat", label="HƯỚNG DẪN", date="2026-12-03T09:00:00+07:00",
        img="photo-1516321318423-f06f85e504b3", alt="Người dùng làm việc trên máy tính xách tay",
        title="Cách kiểm tra Windows và Office đã kích hoạt bản quyền",
        excerpt="Chỉ nhà phát hành mới xác nhận được một giấy phép có hợp lệ hay không — và họ làm việc đó ngay trên máy của bạn. Hướng dẫn kiểm tra trạng thái kích hoạt Windows, Office và Microsoft 365 theo cách chính thức.",
        keyPoints=["Windows: Cài đặt › Hệ thống › Kích hoạt",
                   "Office: Tệp › Tài khoản › Thông tin sản phẩm",
                   "Không dán key vào trang \"kiểm tra key\" không rõ nguồn gốc"],
        blocks=[
            p("Không có công cụ công khai nào của Microsoft cho phép bên thứ ba \"tra cứu\" một product key là thật hay giả. Cách đáng tin duy nhất là xem trạng thái kích hoạt ngay trên máy, nơi Windows và Office đã đối chiếu giấy phép với máy chủ của nhà phát hành."),
            note("Mua key tại DXTechs? Đăng nhập và mở mục Đơn hàng để xem lại key, loại giấy phép và hướng dẫn kích hoạt của từng đơn."),
            h("Windows 11"),
            ol("Mở Cài đặt (Settings) › Hệ thống (System) › Kích hoạt (Activation).",
               "Dòng trạng thái kích hoạt hiển thị \"Đang hoạt động\" (Active) nghĩa là Windows đã được kích hoạt.",
               "Nếu có dòng \"giấy phép kỹ thuật số liên kết với tài khoản Microsoft\", bạn có thể cài lại máy mà không cần nhập lại key."),
            p("Với Windows 10, mục này nằm ở Cài đặt › Cập nhật & Bảo mật (Update & Security) › Kích hoạt."),
            h("Kiểm tra nhanh bằng lệnh", 3),
            p("Mở Command Prompt và chạy các lệnh sau (không cần quyền quản trị):"),
            ul("slmgr /xpr — cho biết Windows đã kích hoạt vĩnh viễn hay có thời hạn.",
               "slmgr /dli — hiển thị thông tin giấy phép, gồm 5 ký tự cuối của key và kênh phân phối (Retail, OEM hoặc Volume)."),
            p("Kênh phân phối giúp bạn đối chiếu với loại giấy phép đã mua. Ví dụ: bạn mua giấy phép bán lẻ nhưng máy báo kênh Volume/KMS là dấu hiệu cần kiểm tra lại nguồn gốc."),
            h("Office (bản mua một lần)"),
            ol("Mở Word hoặc Excel › Tệp (File) › Tài khoản (Account).",
               "Mục Thông tin sản phẩm (Product Information) hiển thị \"Sản phẩm đã được kích hoạt\" (Product Activated) cùng tên phiên bản."),
            h("Microsoft 365 (thuê bao)"),
            p("Đăng nhập trang tài khoản Microsoft, mục Dịch vụ & gói đăng ký, để xem gói đang dùng và ngày gia hạn. Trong ứng dụng Office, mục Tệp › Tài khoản cũng hiển thị tên gói đăng ký."),
            h("Phần mềm diệt virus và phần mềm khác"),
            p("Hầu hết phần mềm có mục Giấy phép hoặc Tài khoản trong ứng dụng, hiển thị trạng thái và ngày hết hạn. Đối chiếu ngày hết hạn với thời hạn ghi trên đơn hàng."),
            h("Nếu máy báo chưa kích hoạt"),
            ul("Kiểm tra kết nối Internet và ngày giờ của máy.",
               "Kiểm tra phiên bản: key Windows Pro không kích hoạt được Windows Home và ngược lại.",
               "Dùng nút Khắc phục sự cố (Troubleshoot) trong trang Kích hoạt của Windows.",
               "Nếu mua tại DXTechs: liên hệ hỗ trợ kèm mã đơn hàng. Không gửi key qua bình luận hay nhóm chat công khai."),
            note("Không dán key vào các trang web \"kiểm tra key miễn phí\" không rõ nguồn gốc: key có thể bị thu thập và dùng mất lượt kích hoạt. Cũng không dùng công cụ \"kích hoạt\" không chính thức — đây là nguồn phát tán mã độc phổ biến.", "warn"),
            faq("Trang web báo key \"hợp lệ\" có nghĩa là key chính hãng không?",
                "Không. Chỉ nhà phát hành xác nhận được giấy phép, thông qua bước kích hoạt trên máy. Một trang web bên ngoài nhiều nhất chỉ kiểm tra được định dạng ký tự."),
        ]),
]


def news(n):
    return post("news", n["slug"], n["title"], n["excerpt"], n["label"], n["blocks"],
                publishedAt=n["date"], readingMinutes=None, coverImageUrl=IMG.format(n["img"]),
                coverImageAlt=n["alt"], keyPoints=n["keyPoints"], isFeatured=False)


def main():
    data = json.loads(SEED.read_text(encoding="utf-8"))
    existing = {(x["postType"], x["slug"]) for x in data["posts"]}
    new = ([book(i, *b) for i, b in enumerate(BOOKS)]
           + [download(i, *d) for i, d in enumerate(DOWNLOADS)]
           + [term(i, *g) for i, g in enumerate(GLOSSARY)]
           + [news(n) for n in NEWS])
    added = [x for x in new if (x["postType"], x["slug"]) not in existing]
    for x in added:
        x.setdefault("isFeatured", False)
    data["posts"].extend(added)
    SEED.write_text(json.dumps(data, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    by_type = {}
    for x in added:
        by_type[x["postType"]] = by_type.get(x["postType"], 0) + 1
    print(f"Thêm {len(added)} bài (bỏ qua {len(new) - len(added)} đã có):", by_type)


if __name__ == "__main__":
    main()
