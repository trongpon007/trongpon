# Implementation Log: KBH Smart Dashboard Restoration
**Date:** 2026-05-04
**Project:** KBH Smart Dashboard (.NET 11 Backend)

## 1. Clinical Journey Logic (7 Steps)
The dashboard categorization has been restored to match the legacy Google Apps Script and HOSxP production standards based on `cur_dep` (Department Code) and `kskdepartment` names.

| Step | Description | Logic / Department Codes |
| :--- | :--- | :--- |
| **1** | Registration | `cur_dep = '091'` |
| **2** | Screening | `cur_department LIKE '%จุดซักประวัติ%'` |
| **3** | Wait Lab/X-Ray | `cur_dep = '062'` |
| **4** | Wait Doctor | `cur_dep IN ('211','164','330','321')` (ER/General) |
| **5** | Wait Payment | (Automatic transition/Placeholder) |
| **6** | Wait Medicine | `cur_dep IN ('180','212','313','194','227')` |
| **7** | Finished | `cur_dep IN ('174','999','284','177','148','210','277','176')` OR `an IS NOT NULL` (Admitted) |

## 2. Era-Agnostic Date Handling
To resolve the mismatch between local Thai system settings (BE) and PostgreSQL standard storage (CE), the following mechanisms were implemented:
- **Auto-Detection:** The API checks the `max(vstdate)` in the database. If the year is > 2500, it treats the database as BE.
- **Smart Fallback:** If a requested date has 0 records, the API automatically redirects to the most recent date that actually contains data.
- **Culture Locking:** Forced `CultureInfo.InvariantCulture` on all `DateTime.ToString()` calls to ensure SQL queries always use `YYYY-MM-DD` (Gregorian) when talking to the database.

## 3. Performance Metrics Calculation
The real-time averages are calculated using specialized subqueries to avoid complex grouping errors:
- **Lab Wait Time:** `AVG(report_time - order_time)` from `lab_head`.
- **Medicine Wait Time:** `AVG(rxtime - vsttime)` from `opitemrece` joined with `ovst`.
- **Total Time:** Calculated from `vsttime` relative to current status.

## 4. Technical Configuration
- **Database:** PostgreSQL (HOSxP Slave)
- **Framework:** ASP.NET Core Minimal API
- **Key Files:** `Program.cs` (Contains all SQL and Route logic)

---
**Status:** RESTORED & FUNCTIONAL
**Developer Note:** Ensure that the `kskdepartment` table is always synchronized, as the Screening step relies on the string match 'จุดซักประวัติ'.
