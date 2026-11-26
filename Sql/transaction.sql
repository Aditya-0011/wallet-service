/*
    OutCodes:
        -1: Success

        0: Record exists

        1: Record not found

        2: Db Error

        3: Child records exists

        4: Invalid argument

        5: Related record not found
*/

create table if not exists wallet.transaction(
    id int generated always as identity primary key,
    userId int not null,
    categoryId int not null,
    description varchar(255) not null,
    amount numeric(15,2) not null constraint chk_wallet_transaction_amount_pos check (amount > 0),
    createdAt timestamptz not null default now(),
    updatedAt timestamptz not null default now()
);
create index if not exists idx_wallet_transaction_userId_categoryId_createdAt on wallet.transaction(userId, categoryId, createdAt desc);
create index if not exists idx_wallet_transaction_userId_createdAt_id on wallet.transaction(userId, createdAt desc, id desc);
create index if not exists idx_wallet_transaction_userId_updatedAt_id on wallet.transaction(userId, updatedAt desc, id desc);

create table if not exists wallet.transaction_update(
    id int generated always as identity primary key,
    transactionId int not null,
    userId int not null,
    previousCategoryId int not null,
    currentCategoryId int not null,
    previousDescription varchar(255) not null,
    currentDescription varchar(255) not null,
    previousAmount numeric(15,2) not null constraint chk_wallet_transaction_update_previous_amount_pos check (previousAmount > 0),
    currentAmount numeric(15,2) not null constraint chk_wallet_transaction_update_current_amount_pos check (currentAmount > 0),
    createdAt timestamptz not null default now()
);
create index if not exists idx_wallet_transaction_updates_transactionId_userId on wallet.transaction_update(transactionId, userId);
create index if not exists idx_wallet_transaction_update_userId_previousCategoryId on wallet.transaction_update(userId, previousCategoryId);
create index if not exists idx_wallet_transaction_update_userId_currentCategoryId on wallet.transaction_update(userId, currentCategoryId);

create or replace function wallet.edit_transaction(
    in p_id int,
    in p_userId int,
    in p_categoryId int,
    in p_description varchar,
    in p_amount numeric,
    out outcode smallint
)
as $$
declare
    i_old_amount numeric;
    i_old_createdAt timestamptz;
    i_old_category_type smallint;
    i_old_cataegory_id int;
    i_old_description varchar;

    i_category_type smallint;
    i_new_createdAt timestamptz;
    i_current_month_start timestamptz;
    i_current_week_start timestamptz;
    i_account_updated_at timestamptz;
    i_now timestamptz;

    i_reset_month boolean := false;
    i_reset_week boolean := false;
begin
    if p_amount is null or p_amount <= 0 or p_amount <> round(p_amount, 2) then
        outcode := 4;
        return;
    end if;

    insert into wallet.user(id, allIncome, allExpense, monthIncome, monthExpense, weekIncome, weekExpense)
    values(p_userId, 0.00, 0.00, 0.00, 0.00, 0.00, 0.00)
    on conflict (id) do nothing;

    select updatedAt into i_account_updated_at from wallet.user where id = p_userId for update;
    if not found then
        outcode := 1;
        return;
    end if;

    i_now := clock_timestamp();

    select type into i_category_type from wallet.category where id = p_categoryId and userId = p_userId for share;
    if not found then
        outcode := 5;
        return;
    end if;

    i_current_month_start := date_trunc('month', i_now, 'Asia/Kolkata');
    i_current_week_start := date_trunc('week', i_now, 'Asia/Kolkata');

    if i_account_updated_at < i_current_month_start then
        i_reset_month := true;
    end if;

    if i_account_updated_at < i_current_week_start then
        i_reset_week := true;
    end if;

    if p_id > 0 then
        select t1.amount, t1.description, t1.createdAt, t2.id, t2.type 
        into i_old_amount, i_old_description, i_old_createdAt, i_old_cataegory_id, i_old_category_type
        from wallet.transaction t1 join wallet.category t2 
        on t1.categoryId = t2.id 
        where t1.id = p_id and t1.userId = p_userId for update of t1;
        if not found then
            outcode := 1;
            return;
        end if;
        
        i_new_createdAt := i_old_createdAt;
        
        update wallet.transaction set 
            categoryId = p_categoryId,
            description = p_description,
            amount = p_amount,
            updatedAt = i_now
        where id = p_id and userId = p_userId;

        insert into wallet.transaction_update(
            transactionId,
            userId,
            previousCategoryId,
            currentCategoryId,
            previousDescription,
            currentDescription,
            previousAmount,
            currentAmount,
            createdAt
        )
        values(
            p_id,
            p_userId,
            i_old_cataegory_id,
            p_categoryId,
            i_old_description,
            p_description,
            i_old_amount,
            p_amount,
            i_now
        );

        update wallet.user set
            allIncome = allIncome
                        - case when i_old_category_type = 1 then i_old_amount else 0 end
                        + case when i_category_type = 1 then p_amount else 0 end,
            allExpense = allExpense
                        - case when i_old_category_type = 2 then i_old_amount else 0 end
                        + case when i_category_type = 2 then p_amount else 0 end,

            monthIncome = case 
                when i_reset_month then case when i_category_type = 1 and i_new_createdAt >= i_current_month_start then p_amount else 0 end
                else monthIncome 
                    - case when i_old_category_type = 1 and i_old_createdAt >= i_current_month_start then i_old_amount else 0 end
                    + case when i_category_type = 1 and i_new_createdAt >= i_current_month_start then p_amount else 0 end
            end,

            monthExpense = case 
                when i_reset_month then case when i_category_type = 2 and i_new_createdAt >= i_current_month_start then p_amount else 0 end
                else monthExpense 
                    - case when i_old_category_type = 2 and i_old_createdAt >= i_current_month_start then i_old_amount else 0 end
                    + case when i_category_type = 2 and i_new_createdAt >= i_current_month_start then p_amount else 0 end
            end,

            weekIncome = case 
                when i_reset_week then case when i_category_type = 1 and i_new_createdAt >= i_current_week_start then p_amount else 0 end
                else weekIncome 
                    - case when i_old_category_type = 1 and i_old_createdAt >= i_current_week_start then i_old_amount else 0 end
                    + case when i_category_type = 1 and i_new_createdAt >= i_current_week_start then p_amount else 0 end
            end,

            weekExpense = case 
                when i_reset_week then case when i_category_type = 2 and i_new_createdAt >= i_current_week_start then p_amount else 0 end
                else weekExpense 
                    - case when i_old_category_type = 2 and i_old_createdAt >= i_current_week_start then i_old_amount else 0 end
                    + case when i_category_type = 2 and i_new_createdAt >= i_current_week_start then p_amount else 0 end
            end,

            updatedAt = i_now
        where id = p_userId;

        outcode := -1;

    else
        i_new_createdAt := i_now;

        insert into wallet.transaction(userId, categoryId, description, amount, createdAt, updatedAt)
        values(p_userId, p_categoryId, p_description, p_amount, i_now, i_now);

        update wallet.user set
            allIncome = allIncome + case when i_category_type = 1 then p_amount else 0 end,
            allExpense = allExpense + case when i_category_type = 2 then p_amount else 0 end,

            monthIncome = case 
                when i_reset_month then case when i_category_type = 1 and i_new_createdAt >= i_current_month_start then p_amount else 0 end
                else monthIncome + case when i_category_type = 1 and i_new_createdAt >= i_current_month_start then p_amount else 0 end
            end,
            monthExpense = case 
                when i_reset_month then case when i_category_type = 2 and i_new_createdAt >= i_current_month_start then p_amount else 0 end
                else monthExpense + case when i_category_type = 2 and i_new_createdAt >= i_current_month_start then p_amount else 0 end
            end,

            weekIncome = case 
                when i_reset_week then case when i_category_type = 1 and i_new_createdAt >= i_current_week_start then p_amount else 0 end
                else weekIncome + case when i_category_type = 1 and i_new_createdAt >= i_current_week_start then p_amount else 0 end
            end,
            weekExpense = case 
                when i_reset_week then case when i_category_type = 2 and i_new_createdAt >= i_current_week_start then p_amount else 0 end
                else weekExpense + case when i_category_type = 2 and i_new_createdAt >= i_current_week_start then p_amount else 0 end
            end,

            updatedAt = i_now
        where id = p_userId;

        outcode := -1;
        
    end if;
    
exception 
    when others then 
        raise warning 'DB Error: %', sqlerrm;
        outcode := 2;
end;
$$ language plpgsql security definer set search_path = '';

create or replace function wallet.delete_transaction(
    in p_id int,
    in p_userId int,
    out outcode smallint
)as 
$$
declare
    i_amount numeric;
    i_createdAt timestamptz;
    i_category_type smallint;

    i_current_month_start timestamptz;
    i_current_week_start timestamptz;
    i_account_updated_at timestamptz;
    i_now timestamptz;

    i_reset_month boolean := false;
    i_reset_week boolean := false;
begin
    select updatedAt into i_account_updated_at from wallet.user where id = p_userId for update;
    if not found then
        outcode := 1;
        return;
    end if;

    i_now := clock_timestamp();

    i_current_month_start := date_trunc('month', i_now, 'Asia/Kolkata');
    i_current_week_start := date_trunc('week', i_now, 'Asia/Kolkata');

    if i_account_updated_at < i_current_month_start then
        i_reset_month := true;
    end if;

    if i_account_updated_at < i_current_week_start then
        i_reset_week := true;
    end if;

    select t1.amount, t1.createdAt, t2.type 
    into i_amount, i_createdAt, i_category_type
    from wallet.transaction t1 join wallet.category t2 
    on t1.categoryId = t2.id 
    where t1.id = p_id and t1.userId = p_userId for update of t1;
    if not found then
        outcode := 1;
        return;
    end if;

    delete from wallet.transaction_update where transactionId = p_id and userId = p_userId;

    delete from wallet.transaction where id = p_id and userId = p_userId;

    update wallet.user set
        allIncome = allIncome - case when i_category_type = 1 then i_amount else 0 end,
        allExpense = allExpense - case when i_category_type = 2 then i_amount else 0 end,

        monthIncome = case
            when i_reset_month then 0
            else monthIncome - case when i_category_type = 1 and i_createdAt >= i_current_month_start then i_amount else 0 end
        end,
        monthExpense = case
            when i_reset_month then 0
            else monthExpense - case when i_category_type = 2 and i_createdAt >= i_current_month_start then i_amount else 0 end
        end,

        weekIncome = case
            when i_reset_week then 0
            else weekIncome - case when i_category_type = 1 and i_createdAt >= i_current_week_start then i_amount else 0 end
        end,
        weekExpense = case
            when i_reset_week then 0
            else weekExpense - case when i_category_type = 2 and i_createdAt >= i_current_week_start then i_amount else 0 end
        end,

        updatedAt = i_now
    where id = p_userId;

    outcode := -1;
exception 
    when others then 
        raise warning 'DB Error: %', sqlerrm;
        outcode := 2;
end;
$$ language plpgsql security definer set search_path = '';

create or replace function wallet.reconcile_user(
    in p_userId int,
    out changed boolean
)as
$$
declare
    i_now timestamptz;
    i_current_month_start timestamptz;
    i_current_week_start timestamptz;

    i_all_income numeric(15, 2);
    i_all_expense numeric(15, 2);
    i_month_income numeric(15, 2);
    i_month_expense numeric(15, 2);
    i_week_income numeric(15, 2);
    i_week_expense numeric(15, 2);
begin
    perform 1 from wallet.user where id = p_userId for update;
    if not found then
        changed := false;
        return;
    end if;

    i_now := clock_timestamp();
    i_current_month_start := date_trunc('month', i_now, 'Asia/Kolkata');
    i_current_week_start := date_trunc('week', i_now, 'Asia/Kolkata');

    select
        coalesce(sum(t.amount) filter (where c.type = 1), 0),
        coalesce(sum(t.amount) filter (where c.type = 2), 0),
        coalesce(sum(t.amount) filter (where c.type = 1 and t.createdAt >= i_current_month_start), 0),
        coalesce(sum(t.amount) filter (where c.type = 2 and t.createdAt >= i_current_month_start), 0),
        coalesce(sum(t.amount) filter (where c.type = 1 and t.createdAt >= i_current_week_start), 0),
        coalesce(sum(t.amount) filter (where c.type = 2 and t.createdAt >= i_current_week_start), 0)
    into i_all_income, i_all_expense, i_month_income, i_month_expense, i_week_income, i_week_expense
    from wallet.transaction t
    join wallet.category c on t.categoryId = c.id
    where t.userId = p_userId;

    update wallet.user set
        allIncome = i_all_income,
        allExpense = i_all_expense,
        monthIncome = i_month_income,
        monthExpense = i_month_expense,
        weekIncome = i_week_income,
        weekExpense = i_week_expense,
        updatedAt = i_now
    where id = p_userId
      and (
        allIncome is distinct from i_all_income
        or allExpense is distinct from i_all_expense
        or (case when updatedAt >= i_current_month_start then monthIncome else 0 end) is distinct from i_month_income
        or (case when updatedAt >= i_current_month_start then monthExpense else 0 end) is distinct from i_month_expense
        or (case when updatedAt >= i_current_week_start then weekIncome else 0 end) is distinct from i_week_income
        or (case when updatedAt >= i_current_week_start then weekExpense else 0 end) is distinct from i_week_expense
      );

    changed := found;
end;
$$ language plpgsql security definer set search_path = '';

revoke insert, update, delete on table wallet.transaction from wallet_service;
revoke insert, update, delete on table wallet.transaction_update from wallet_service;

grant select on table wallet.transaction to wallet_service;
grant select on table wallet.transaction_update to wallet_service;

revoke execute on function
    wallet.edit_transaction(int, int, int, varchar, numeric),
    wallet.delete_transaction(int, int),
    wallet.reconcile_user(int)
from public;

grant execute on function
    wallet.edit_transaction(int, int, int, varchar, numeric),
    wallet.delete_transaction(int, int)
to wallet_service;
