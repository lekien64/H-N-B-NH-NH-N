using System.Collections.Generic;

namespace PatientAppointmentManager.Data
{
    public sealed class MergeRestoreResult
    {
        public int SourceCount { get; set; }
        public int Added { get; set; }
        public int AlreadyPresent { get; set; }
        public int UpdatedToReturned { get; set; }
        public int Conflicts { get; set; }
        public List<string> ConflictExamples { get; private set; }

        public MergeRestoreResult()
        {
            ConflictExamples = new List<string>();
        }

        public string ToVietnameseSummary()
        {
            var text = "Đã xử lý hợp nhất bản sao lưu."
                + "\nTổng lịch trong bản sao lưu: " + SourceCount
                + "\nLịch mới được thêm: " + Added
                + "\nLịch đã có: " + AlreadyPresent
                + "\nLịch được cập nhật thành đã trả: " + UpdatedToReturned
                + "\nXung đột cần kiểm tra: " + Conflicts;

            if (ConflictExamples.Count > 0)
                text += "\n\nMột số xung đột (không tự động gộp):\n- " + string.Join("\n- ", ConflictExamples.ToArray());
            if (Conflicts > ConflictExamples.Count)
                text += "\n... còn " + (Conflicts - ConflictExamples.Count) + " trường hợp khác.";

            return text;
        }
    }
}
