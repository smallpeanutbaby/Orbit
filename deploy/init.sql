-- PostgreSQL 官方镜像只在创建新数据卷时运行此文件。
\getenv orbit_password ORBIT_DB_PASSWORD
CREATE ROLE orbit LOGIN PASSWORD :'orbit_password';
GRANT CONNECT ON DATABASE orbit TO orbit;
GRANT USAGE, CREATE ON SCHEMA public TO orbit;
