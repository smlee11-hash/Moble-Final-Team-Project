-- MES용 DB·계정 만들기 (MySQL 8 / MariaDB 10.11)
-- 실행: mysql -u root -p < sql/create_db.sql
-- 비밀번호 mes1234 는 예시입니다. 바꾸면 appsettings.json 의 MySql 연결 문자열도 같이 바꾸세요.

CREATE DATABASE IF NOT EXISTS wafer_mes CHARACTER SET utf8mb4 COLLATE utf8mb4_unicode_ci;

CREATE USER IF NOT EXISTS 'mes'@'localhost' IDENTIFIED BY 'mes1234';
CREATE USER IF NOT EXISTS 'mes'@'%'         IDENTIFIED BY 'mes1234';   -- 다른 PC(WPF·발표용 노트북)에서 조회할 때

GRANT ALL PRIVILEGES ON wafer_mes.* TO 'mes'@'localhost';
GRANT ALL PRIVILEGES ON wafer_mes.* TO 'mes'@'%';
FLUSH PRIVILEGES;

-- 표는 MES를 처음 실행할 때 자동으로 만들어집니다 (sql/schema_mysql.sql 은 참고용 같은 내용).
-- 비밀번호를 바꾸면 src/WaferMes/appsettings.json 의 "MySql" 연결 문자열도 같이 바꾸세요.
