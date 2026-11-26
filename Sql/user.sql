/*
    OutCodes:
        -1: Success

        0: Record exists

        1: Record not found

        2: Db Error

        3: Child records exists
*/

create table if not exists wallet.user (
    id int primary key,
    allIncome numeric(15, 2) not null default 0,
    allExpense numeric(15, 2) not null default 0,
    monthIncome numeric(15, 2) not null default 0,
    monthExpense numeric(15, 2) not null default 0,
    weekIncome numeric(15, 2) not null default 0,
    weekExpense numeric(15, 2) not null default 0,
    startDate timestamptz not null default now(),
    updatedAt timestamptz not null default now()
);

create or replace function wallet.initiate_user(
    in p_id int, 
    out v_startDate timestamptz,
    out outcode smallint
)
as
$$
begin
    insert into wallet.user(id, allIncome, allExpense, monthIncome, monthExpense, weekIncome, weekExpense)
    values(p_id, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00)
    on conflict (id) do nothing
    returning startDate into v_startDate;

    if found then
        outcode := -1;
        return;
    end if;

    select startDate into v_startDate from wallet.user where id = p_id;
    outcode := 0;

exception 
    when others then 
        raise warning 'DB Error: %', sqlerrm;
        outcode := 2;
end;
$$ language plpgsql security definer set search_path = '';

create or replace function wallet.get_summary(in p_id int)
returns table (
    allIncome numeric,
    allExpense numeric,
    monthIncome numeric,
    monthExpense numeric,
    weekIncome numeric,
    weekExpense numeric,
    startDate timestamptz
)
as $$
    select
        u.allIncome,
        u.allExpense,
        case when u.updatedAt >= date_trunc('month', now(), 'Asia/Kolkata') then u.monthIncome else 0 end,
        case when u.updatedAt >= date_trunc('month', now(), 'Asia/Kolkata') then u.monthExpense else 0 end,
        case when u.updatedAt >= date_trunc('week', now(), 'Asia/Kolkata') then u.weekIncome else 0 end,
        case when u.updatedAt >= date_trunc('week', now(), 'Asia/Kolkata') then u.weekExpense else 0 end,
        u.startDate
    from wallet.user u
    where u.id = p_id;
$$ language sql stable security definer set search_path = '';

create or replace function wallet.delete_user_data(
    in p_userId int,
    out outcode smallint
)
as
$$
begin
    perform 1 from wallet.user where id = p_userId for update;
    perform 1 from wallet.category where userId = p_userId order by id for update;

    delete from wallet.transaction_update
    where userId = p_userId
       or transactionId in (select id from wallet.transaction where userId = p_userId);
    delete from wallet.transaction where userId = p_userId;
    delete from wallet.category where userId = p_userId;
    delete from wallet.user where id = p_userId;

    outcode := -1;

exception
    when others then
        raise warning 'DB Error: %', sqlerrm;
        outcode := 2;
end;
$$ language plpgsql security definer set search_path = '';

create or replace function wallet.list_user_ids()
returns table (userId int)
as $$
begin
    return query
    select u.id from wallet.user u
    union
    select c.userId from wallet.category c
    union
    select t.userId from wallet.transaction t
    union
    select tu.userId from wallet.transaction_update tu
    order by 1;
end;
$$ language plpgsql stable security definer set search_path = '';

revoke all on table wallet.user from wallet_service;

revoke execute on function
    wallet.initiate_user(int),
    wallet.get_summary(int),
    wallet.delete_user_data(int),
    wallet.list_user_ids()
from public;

grant execute on function
    wallet.initiate_user(int),
    wallet.get_summary(int),
    wallet.delete_user_data(int),
    wallet.list_user_ids()
to wallet_service;