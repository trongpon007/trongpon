# Coding Errors & Lessons Learned

This log tracks significant coding mistakes, logic errors, and technical struggles encountered during the development of the KBH Smart Dashboard project. The goal is to prevent repeating these errors and provide a quick reference for recovery.

---

## [2026-05-04] The "4-Hour Revert" Struggle
**Status:** Resolved (Documented in restoration log)

### The Problem (SQL Complexity)
The project involves extremely complex SQL queries (PostgreSQL) that handle HOSxP data. A single character mistake in a join or a where clause in these multi-line queries can break the entire dashboard logic, making it very difficult to track back and fix once integrated into the C# code.

### Root Cause
- **Nested Subqueries:** Extensive use of subqueries for real-time metrics (Lab, Pharmacy, Department journeys).
- **String Interpolation Risks:** Manually replacing `@startDate`, `@endDate`, etc., in large strings can lead to subtle syntax errors.
- **Dependency on String Literals:** Relying on 'จุดซักประวัติ' or hardcoded department IDs makes the queries sensitive to database changes.

### The Lesson & Golden Rules
1. **External Testing First:** Never write/modify complex SQL directly in the C# `Program.cs`. Always test in a dedicated SQL client (pgAdmin/Navicat) first.
2. **Snapshot Before Modify:** If a query is "stable," copy it to this log or a separate `.sql` file before making any major refactoring.
3. **Use Verbatim Strings (@""):** In C#, use verbatim strings for SQL to maintain readability and prevent escape character issues.
4. **Log the Raw SQL:** During development, always print/log the *fully interpolated* SQL string to the console to see exactly what is being sent to PostgreSQL.


---

*(New errors will be logged here as they occur)*
