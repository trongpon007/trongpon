using System.Data;
using Dapper;
using Npgsql;
using Microsoft.AspNetCore.Mvc;
using System.Runtime.InteropServices;
using System.IO.Compression;
using System.Globalization;
using System.Net.Http.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(options => {
    options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
});

var app = builder.Build();
app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

app.Urls.Add("http://0.0.0.0:8080");

string connString = app.Configuration.GetConnectionString("PostgresSlave") ?? "";
string connStringIT = app.Configuration.GetConnectionString("Postgreskrabi_it") ?? "";

// --- API: Dashboard Data ---
app.MapGet("/api/dashboard-data", async (string? date) => {
    try {
        using IDbConnection db = new NpgsqlConnection(connString);
        
        // Find the latest date that actually HAS data (as a reference)
        DateTime? latestWithData = await db.ExecuteScalarAsync<DateTime?>("SELECT max(vstdate::date) FROM ovst");
        DateTime d;
        bool isInitialLoad = string.IsNullOrEmpty(date);
        
        if (isInitialLoad) {
            // Initial load: Default to the latest date that has records
            d = latestWithData ?? DateTime.Today;
        } else {
            // User selected a date: Parse it and adjust Year (BE/CE) if needed
            d = DateTime.Parse(date, CultureInfo.InvariantCulture);
            
            // Intelligent Era Detection: 
            // If DB is in BE (Year > 2500) and user sent CE (Year < 2500), add 543.
            // If DB is in CE (Year < 2500) and user sent BE (Year > 2500), sub 543.
            if (latestWithData.HasValue) {
                if (latestWithData.Value.Year > 2500 && d.Year < 2100) d = d.AddYears(543);
                else if (latestWithData.Value.Year < 2100 && d.Year > 2500) d = d.AddYears(-543);
            }
        }
        
        var ds = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        
        // Note: We NO LONGER force fallback here if isInitialLoad is false. 
        // This allows users to see empty dates if they specifically select them.

        // --- Section 1: api_patient (Main Stats & Journey) ---
        var patientSql = @"
            WITH basedata AS (
                SELECT o.vn, o.hn, o.an, o.oqueue, o.vstdate, o.vsttime, o.spclty, o.cur_dep, o.pttype,
                    COALESCE((SELECT 'Y' FROM oapp o2 WHERE o2.hn = o.hn AND o2.nextdate = o.vstdate LIMIT 1), 'N') as is_appoint,
                    -- Time Data
                    (SELECT min(lh.order_date + lh.order_time) FROM lab_head lh WHERE lh.vn::text = o.vn::text) AS lab_order,
                    (SELECT min(lh.order_date + lh.report_time) FROM lab_head lh WHERE lh.vn::text = o.vn::text) AS lab_result,
                    (SELECT min(r.review_start_datetime) FROM rx_stat r WHERE r.vn::text = o.vn::text) AS drug_start,
                    (SELECT min(r.dispense_datetime) FROM rx_stat r WHERE r.vn::text = o.vn::text) AS drug_dis,
                    (SELECT max(r.debt_date_time) FROM rcpt_debt r WHERE r.vn::text = o.vn::text) AS bill_finish,
                    -- Last Activity
                    (SELECT MAX(last_act) FROM (
                        SELECT MAX(report_date + report_time) as last_act FROM lab_head WHERE vn::text = o.vn::text
                        UNION ALL SELECT MAX(review_finish_datetime) FROM rx_stat WHERE vn::text = o.vn::text
                        UNION ALL SELECT MAX(debt_date_time) FROM rcpt_debt WHERE vn::text = o.vn::text
                        UNION ALL SELECT MAX(bill_date_time) FROM rcpt_print WHERE vn::text = o.vn::text
                        UNION ALL SELECT MAX(entry_datetime) FROM dental_care WHERE vn::text = o.vn::text
                    ) t) AS last_activity_time,
                    (SELECT k.department FROM kskdepartment k WHERE k.depcode = o.cur_dep LIMIT 1) AS cur_department
                FROM ovst o
                WHERE o.vstdate::date = @ds::date
            ),
            calculated_data AS (
                SELECT *,
                    -- Minutes calculation (User Logic)
                    round(EXTRACT(epoch FROM (CASE WHEN lab_result >= lab_order THEN lab_result - lab_order ELSE (lab_result + interval '1 day') - lab_order END)) / 60) AS lab_time_use_minute,
                    round(EXTRACT(epoch FROM (CASE WHEN drug_dis >= drug_start THEN drug_dis - drug_start ELSE (drug_dis + interval '1 day') - drug_start END)) / 60) AS drug_time_use_minute,
                    CASE WHEN last_activity_time IS NOT NULL AND vsttime IS NOT NULL THEN
                        round(EXTRACT(epoch FROM (last_activity_time - (vstdate + vsttime))) / 60)
                    ELSE NULL END AS patient_time_minute,
                    -- Timeline Logic (User Logic)
                    CASE
                        WHEN drug_dis IS NOT NULL OR lab_result IS NOT NULL OR (cur_dep = ANY (ARRAY['174', '999', '284', '177', '148', '210', '277', '176'])) OR an IS NOT NULL OR pttype = 'L1' OR cur_department::text ~~ '%LAB%' OR (now() - bill_finish::timestamp) > '01:00:00'::interval THEN '7'
                        WHEN cur_dep = ANY (ARRAY['180', '212', '313', '194', '227']) THEN '6'
                        WHEN cur_dep = ANY (ARRAY['211', '164', '330', '321']) THEN '4'
                        WHEN cur_department::text ~~ '%จุดซักประวัติ%' THEN '2'
                        WHEN cur_dep = '091' THEN '1'
                        ELSE '4'
                    END AS timeline
                FROM basedata
            )
            SELECT 
                count(*) as total,
                count(CASE WHEN is_appoint = 'Y' THEN 1 END) as appoints,
                count(CASE WHEN timeline = '1' THEN 1 END) as s1_total,
                count(CASE WHEN timeline = '2' THEN 1 END) as s2_total,
                count(CASE WHEN timeline = '3' THEN 1 END) as s3_total,
                count(CASE WHEN timeline = '4' THEN 1 END) as s4_total,
                count(CASE WHEN timeline = '5' THEN 1 END) as s5_total,
                count(CASE WHEN timeline = '6' THEN 1 END) as s6_total,
                count(CASE WHEN timeline = '7' THEN 1 END) as s7_total,
                count(CASE WHEN spclty = '16' THEN 1 END) as er_count,
                count(CASE WHEN spclty = '16' AND timeline != '7' THEN 1 END) as er_treating_count,
                -- Filter outliers and negative values (Matching Google Script logic)
                AVG(CASE WHEN patient_time_minute > 0 AND patient_time_minute < 720 THEN patient_time_minute END) as avg_total,
                AVG(CASE WHEN lab_time_use_minute > 0 AND lab_time_use_minute < 480 THEN lab_time_use_minute END) as avg_lab,
                AVG(CASE WHEN drug_time_use_minute > 0 AND drug_time_use_minute < 480 THEN drug_time_use_minute END) as avg_drug
            FROM calculated_data";

        var stats = await db.QueryFirstOrDefaultAsync<dynamic>(patientSql, new { ds });

        // --- Section 2: api_an (Ward Data) ---
        var wardSql = @"
            SELECT a.ward, (select name from ward w where w.ward = a.ward) as ward_name, 
                   (select bedcount from ward w where w.ward = a.ward) as real_bedcount,
                   count(a.an) as occupied
            FROM an_stat a
            WHERE dchdate IS NULL 
              AND a.ward NOT IN ('02')
              AND a.last_sync_datetime >= NOW() - INTERVAL '5 days'
            GROUP BY a.ward, ward_name, real_bedcount
            ORDER BY occupied DESC";
        var wardRows = await db.QueryAsync<dynamic>(wardSql);

        var totalOvst = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ovst");
        var totalIpt = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM ipt");
        var totalPatient = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM patient");
        var latestDateDb = await db.ExecuteScalarAsync<DateTime?>("SELECT max(vstdate) FROM ovst");
        var sampleDates = await db.QueryAsync<string>("SELECT DISTINCT vstdate::text FROM ovst ORDER BY vstdate DESC LIMIT 5");

        var pttypeSql = "SELECT COALESCE((SELECT name FROM pttype p WHERE p.pttype = o.pttype), 'อื่นๆ') as pttype_name, count(*) as count FROM ovst o WHERE o.vstdate::date = @ds::date GROUP BY pttype_name";
        var pttypeRows = await db.QueryAsync<dynamic>(pttypeSql, new { ds });

        var hourlySql = "SELECT LPAD(extract(hour from vsttime::time)::text, 2, '0') as hr, count(*) as count FROM ovst WHERE vstdate::date = @ds::date GROUP BY hr ORDER BY hr";
        var hourlyRows = await db.QueryAsync<dynamic>(hourlySql, new { ds });

        return Results.Ok(new {
            lastUpdateStr = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss"),
            latestDateStr = latestDateDb?.ToString("dd/MM/yyyy"),
            queryDate = ds,
            totalVisits = (int)(stats?.total ?? 0),
            appointCount = (int)(stats?.appoints ?? 0),
            erCount = (int)(stats?.er_count ?? 0), 
            erTreatingCount = (int)(stats?.er_treating_count ?? 0),
            journeyData = new { 
                step1 = (int)(stats?.s1_total ?? 0), step2 = (int)(stats?.s2_total ?? 0), step3 = (int)(stats?.s3_total ?? 0), 
                step4 = (int)(stats?.s4_total ?? 0), step5 = (int)(stats?.s5_total ?? 0), step6 = (int)(stats?.s6_total ?? 0), step7 = (int)(stats?.s7_total ?? 0) 
            },
            debug = new {
                total_ovst = totalOvst,
                total_ipt = totalIpt,
                total_patient = totalPatient,
                sample_dates = sampleDates,
                connection_string = connString.Split(';')[1] 
            },
            avgTotalTime = Math.Round((double?)(stats?.avg_total) ?? 0), 
            avgLabTime = Math.Round((double?)(stats?.avg_lab) ?? 0), 
            avgDrugTime = Math.Round((double?)(stats?.avg_drug) ?? 0),
            pttypeData = pttypeRows.Select(x => new[] { (string)x.pttype_name, x.count.ToString() }),
            hourlyData = hourlyRows.Select(x => new[] { (string)x.hr, x.count.ToString() }),
            wardData = wardRows.Select(w => new { name = (string)w.ward_name, occupied = (int)w.occupied, rate = (int)w.real_bedcount > 0 ? ((double)w.occupied / (int)w.real_bedcount * 100) : 0 })
        });
    } catch (Exception ex) { return Results.Problem(ex.Message); }
});

// --- API: Doctor Data (Section 3: api_doctor) ---
app.MapGet("/api/doctor-data", async (string? date) => {
    try {
        using IDbConnection db = new NpgsqlConnection(connString);
        DateTime? latestInDb = await db.ExecuteScalarAsync<DateTime?>("SELECT max(vstdate) FROM ovst");
        DateTime d = string.IsNullOrEmpty(date) ? (latestInDb ?? DateTime.Today) : DateTime.Parse(date, CultureInfo.InvariantCulture);
        if (latestInDb?.Year > 2500 && d.Year < 2500) d = d.AddYears(543);
        string ds = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var doctorSql = @"
            WITH BaseData AS (
                SELECT s.vn, s.doctor, s.service_begin_datetime, s.ovst_service_time_type_code, o.vstdate, o.vsttime,
                    CASE WHEN k.spclty IN ('11','23','26','10','12','13','14','15','16','17','18','19','22','27','30','34') THEN '21' ELSE k.spclty END AS spclty_group,
                    CASE WHEN k.spclty IN ('11','23','26','10','12','13','14','15','16','17','18','19','22','27','30','34') THEN 'แผนกอื่นๆ' ELSE l.name END AS spclty_group_name
                FROM ovst_service_time s
                JOIN ovst o ON o.vn = s.vn
                JOIN kskdepartment k ON k.depcode = s.depcode
                LEFT JOIN spclty l ON l.spclty = k.spclty
                WHERE o.vstdate = @ds::date
            ),
            VisitStats AS (
                SELECT spclty_group, COUNT(DISTINCT vn) AS total_visits
                FROM BaseData GROUP BY spclty_group
            ),
            DoctorServiceData AS (
                SELECT b.spclty_group, b.spclty_group_name, b.doctor, doc.officer_name AS doctor_name, b.vn, b.service_begin_datetime
                FROM BaseData b
                JOIN officer doc ON doc.officer_doctor_code = b.doctor AND doc.officer_group_list_text LIKE '%DOCTOR%'
                WHERE b.ovst_service_time_type_code LIKE '%OPD-DOCTOR%'
            ),
            DoctorVisitCounts AS (
                SELECT spclty_group, COUNT(DISTINCT vn) AS total_doctor_visits
                FROM DoctorServiceData GROUP BY spclty_group
            ),
            DoctorFirstTimes AS (
                SELECT spclty_group, spclty_group_name, doctor, doctor_name, MIN(service_begin_datetime)::TIME AS doctor_first_time
                FROM DoctorServiceData GROUP BY spclty_group, spclty_group_name, doctor, doctor_name
            ),
            DeptSummary AS (
                SELECT spclty_group, spclty_group_name, MIN(doctor_first_time) AS first_service_time, COUNT(DISTINCT doctor) AS total_doctors,
                    COUNT(CASE WHEN doctor_first_time <= '08:59:59' THEN 1 END) AS doctor_count_before_0900,
                    COUNT(CASE WHEN doctor_first_time > '08:59:59' THEN 1 END) AS doctor_count_after_0900,
                    STRING_AGG(doctor_name, ', ') AS doctor_names_list
                FROM DoctorFirstTimes GROUP BY spclty_group, spclty_group_name
            )
            SELECT vs.spclty_group as spclty, COALESCE(ds.spclty_group_name, (SELECT name FROM spclty WHERE spclty = vs.spclty_group)) as spclty_name,
                ds.first_service_time, COALESCE(ds.doctor_count_before_0900, 0) as doctor_before, COALESCE(ds.doctor_count_after_0900, 0) as doctor_after,
                vs.total_visits, COALESCE(ds.total_doctors, 0) as doctors, COALESCE(dvc.total_doctor_visits, 0) as doctor_visits,
                ds.doctor_names_list as doctor_name
            FROM VisitStats vs
            LEFT JOIN DeptSummary ds ON ds.spclty_group = vs.spclty_group
            LEFT JOIN DoctorVisitCounts dvc ON dvc.spclty_group = vs.spclty_group
            ORDER BY ds.first_service_time ASC NULLS LAST   ";

        var doctorRows = await db.QueryAsync<dynamic>(doctorSql, new { ds });
        var totalSeenDoctorSql = @"
            SELECT COUNT(DISTINCT s.vn) 
            FROM ovst_service_time s
            JOIN ovst o ON o.vn = s.vn
            WHERE o.vstdate = @ds::date 
            AND s.ovst_service_time_type_code LIKE '%OPD-DOCTOR%'";
        var totalSeenDoctor = await db.ExecuteScalarAsync<int>(totalSeenDoctorSql, new { ds });

        return Results.Ok(new { success = true, data = doctorRows, totalSeenDoctor = totalSeenDoctor });
    } catch (Exception ex) { return Results.Problem(ex.Message); }
});

// --- API: Analysis Slots ---
app.MapGet("/api/analysis-slots", async (string startDate, string endDate) => {
    try {
        using IDbConnection db = new NpgsqlConnection(connString);
        DateTime s = DateTime.Parse(startDate, CultureInfo.InvariantCulture);
        DateTime e = DateTime.Parse(endDate, CultureInfo.InvariantCulture);
        
        var latestYear = await db.ExecuteScalarAsync<int>("SELECT extract(year from max(vstdate)) FROM ovst");
        if (latestYear > 2500 && s.Year < 2500) { s = s.AddYears(543); e = e.AddYears(543); }

        var sql = @"
            SELECT 
                LPAD(extract(hour from vsttime::time)::text, 2, '0') as hour, 
                extract(dow from vstdate) as day_of_week,
                to_char(vstdate, 'YYYY-MM') as month_str,
                count(*) as count 
            FROM ovst 
            WHERE vstdate BETWEEN @s::date AND @e::date 
            GROUP BY hour, day_of_week, month_str 
            ORDER BY month_str, day_of_week, hour";
        var results = await db.QueryAsync<dynamic>(sql, new { s, e });
        return Results.Ok(results.Select(x => new { 
            hour = (string)x.hour, 
            dayOfWeek = (int)(double)x.day_of_week, 
            monthStr = (string)x.month_str, 
            count = (int)(long)x.count 
        }));
    } catch (Exception ex) { return Results.Problem(ex.Message); }
});

// --- API: Report System ---
app.MapGet("/api/report-list", async () => {
    try {
        using IDbConnection db = new NpgsqlConnection(connStringIT);
        var tableExists = await db.ExecuteScalarAsync<int>("SELECT count(*) FROM information_schema.tables WHERE table_name = 'report_groups'");
        if (tableExists == 0) return Results.Ok(new List<object>()); 

        var sql = @"
            SELECT g.id as group_id, g.group_name, g.sort_order as group_sort,
                   r.id as report_id, r.title, r.description, r.sql_query, r.chart_type, r.param_type, r.sort_order
            FROM report_groups g 
            LEFT JOIN reports r ON g.id = r.group_id 
            ORDER BY g.sort_order, r.sort_order";
        return Results.Ok(await db.QueryAsync(sql));
    } catch { return Results.Ok(new List<object>()); }
});

app.MapPost("/api/report-groups", async (dynamic group) => {
    using IDbConnection db = new NpgsqlConnection(connStringIT);
    await db.ExecuteAsync("INSERT INTO report_groups (group_name, sort_order) VALUES (@groupName, @sortOrder)", (object)group);
    return Results.Ok();
});

app.MapPost("/api/reports", async (dynamic r) => {
    using IDbConnection db = new NpgsqlConnection(connStringIT);
    await db.ExecuteAsync(@"INSERT INTO reports (group_id, title, description, sql_query, chart_type, param_type, sort_order) 
                            VALUES (@groupId, @title, @description, @sqlQuery, @chartType, @paramType, @sortOrder)", (object)r);
    return Results.Ok();
});

app.MapPut("/api/reports/{id}", async (int id, dynamic r) => {
    using IDbConnection db = new NpgsqlConnection(connStringIT);
    await db.ExecuteAsync(@"UPDATE reports SET group_id=@groupId, title=@title, description=@description, 
                            sql_query=@sqlQuery, chart_type=@chartType, param_type=@paramType, sort_order=@sortOrder WHERE id=@id", 
                            new { id, r.groupId, r.title, r.description, r.sqlQuery, r.chartType, r.paramType, r.sortOrder });
    return Results.Ok();
});

app.MapDelete("/api/reports/{id}", async (int id) => {
    using IDbConnection db = new NpgsqlConnection(connStringIT);
    await db.ExecuteAsync("DELETE FROM reports WHERE id=@id", new { id });
    return Results.Ok();
});

// --- API: Execute Report ---
app.MapGet("/api/report-data/{id}", async (int id, string? startDate, string? endDate, string? hn, string? an) => {
    try {
        using IDbConnection dbIT = new NpgsqlConnection(connStringIT);
        var report = await dbIT.QueryFirstOrDefaultAsync<dynamic>("SELECT * FROM reports WHERE id=@id", new { id });
        if (report == null) return Results.NotFound("Report definition not found");

        string sql = report.sql_query;
        sql = sql.Replace("@startDate", $"'{startDate}'");
        sql = sql.Replace("@endDate", $"'{endDate}'");
        sql = sql.Replace("@hn", $"'{hn}'");
        sql = sql.Replace("@an", $"'{an}'");

        using IDbConnection dbSlave = new NpgsqlConnection(connString);
        var rows = await dbSlave.QueryAsync<dynamic>(sql);

        return Results.Ok(new { title = report.title, description = report.description, chartType = report.chart_type ?? "none", rows = rows });
    } catch (Exception ex) { return Results.Json(new { error = ex.Message }, statusCode: 500); }
});

// --- API: Debug Latest Date ---
app.MapGet("/api/debug/latest-date", async () => {
    try {
        using IDbConnection db = new NpgsqlConnection(connString);
        var latest = await db.ExecuteScalarAsync<DateTime?>("SELECT max(vstdate) FROM ovst");
        return Results.Ok(new { latestDate = latest?.ToString("yyyy-MM-dd") });
    } catch (Exception ex) { return Results.Problem(ex.Message); }
});

// --- API: Gemini Insight ---
app.MapGet("/api/gemini/patient-insight/{hn}", async (string hn) => {
    try {
        var apiKey = app.Configuration["Gemini:ApiKey"];
        using IDbConnection db = new NpgsqlConnection(connString);
        var patient = await db.QueryFirstOrDefaultAsync<dynamic>("SELECT hn, concat(pname, fname, ' ', lname) as fullname, sex FROM patient WHERE hn = @hn LIMIT 1", new { hn });
        if (patient == null) return Results.NotFound("Patient not found");
        using var client = new HttpClient();
        var requestObj = new { contents = new[] { new { parts = new[] { new { text = $"วิเคราะห์ข้อมูล HN: {hn} ชื่อ: {patient.fullname} สรุปสุขภาพเบื้องต้น" } } } } };
        var response = await client.PostAsJsonAsync($"https://generativelanguage.googleapis.com/v1beta/models/gemini-1.5-flash:generateContent?key={apiKey}", requestObj);
        var result = await response.Content.ReadFromJsonAsync<dynamic>();
        return Results.Ok(new { summary = result?.candidates[0].content.parts[0].text, patientInfo = patient });
    } catch (Exception ex) { return Results.Problem(ex.Message); }
});

// Initialize Report Tables
using (var db = new NpgsqlConnection(connStringIT)) {
    db.Open();
    db.Execute(@"
        CREATE TABLE IF NOT EXISTS report_groups (id SERIAL PRIMARY KEY, group_name TEXT, sort_order INT);
        CREATE TABLE IF NOT EXISTS reports (
            id SERIAL PRIMARY KEY, group_id INT, title TEXT, description TEXT, 
            sql_query TEXT, chart_type TEXT, param_type TEXT, sort_order INT
        );
    ");
}

app.Run();
