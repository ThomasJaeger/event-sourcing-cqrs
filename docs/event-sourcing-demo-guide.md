# Demonstrating event sourcing and CQRS

Use the Orders workspace to make a change and the Operations console to explain it.
Follow the [setup instructions](../README.md#running-it) with PostgreSQL and run
[the seeder](../README.md#seeding-the-demo-scenarios) against a disposable database.
Each site has its own operator sign-in.

## A five-minute demonstration

1. In **Orders**, choose **Cancelled** and select the seeded order for **$29.97**.
   Use the clock button or click the row outside the ID links. On a phone, the
   history appears below the table.
2. Select **Placed** and then **Cancelled** in the history. The status changed
   and the total stayed the same. Choose **Compare two steps** to see the items,
   address and total at versions 4 and 5. Change the earlier step to see the draft.
3. Select step 5 and choose **Inspect in Admin**. Sign in to the console if prompted.
   The event inspector opens the same order at version 5. The **Change** view
   shows the transition from Placed to Cancelled. **Event metadata** shows the
   correlation ID and source. **JSON** shows the interpreted payload.
4. Choose **Trace this workflow**. Follow the payment authorization, failed inventory
   reservation, cancellation and voided authorization. The stored reservation failure
   identifies the unmapped SKU. Choose **All events** for the process manager’s
   intermediate steps. Each aggregate stream link opens the version involved.
5. Follow **Open audit trail for this workflow**. Expand **Stored JSON** on the
   cancellation to inspect the original payload and metadata. Compare the reason,
   actor, source, tenant, correlation and causation with the event inspector.

The direct link requires console permission and a configured `ADMIN_CONSOLE_BASE_URL`.
The Web demo profile sets the address. You can also paste a default-tenant order ID
into **Overview** in Admin. For any other tenant, use the full stream ID.

## Create your own example

1. Choose **Inventory** and note an available SKU, such as `NOTEBOOK`.
2. Choose **New order**, enter a customer GUID and start a draft. Add two units
   at $12.50 each. The example order aggregate accepts USD.
3. Enter a shipping address, review the $25.00 total and place the order. Watch
   the order activity and the available quantity in a second tab.
4. While the order is still eligible for cancellation, choose **Cancel Order**.
   Enter a reason such as “Customer requested a later delivery” and confirm.
   Open **View order history** and compare the steps before and after cancellation.
   The reason becomes part of the recorded history. Use fictional data for the demo.

A manual cancellation and an inventory failure can produce different traces.
Use the events actually recorded for the order you are demonstrating.

## What each view demonstrates

| View | Demonstration |
| --- | --- |
| Orders and My orders | Search and status filters operate on the loaded page. The history preview reads one order on demand. |
| Compare two steps | Selecting two captured states explains changes to status, items, shipping and total. |
| Admin order history | The aggregate’s current handlers reconstruct earlier states without executing commands. |
| Audit | Exact stream, correlation, tenant and actor filters can be combined. The original JSON is available alongside the interpreted data. |
| Workflow | A correlation can span aggregate and process-manager streams. A partial or cross-tenant trace always shows every returned event. |
| Projections | Each read model advances independently. Its checkpoint can trail the event-store head. |
| Rebuild | A tenant’s order-throughput read model can be rebuilt from retained events. This operation requires confirmation. |

## An optional CQRS recovery demonstration

Open **Projections** and choose **Refresh status**. After the demo settles, look
for **Idle**, zero quarantines and no overdue commands. Check the last successful
dispatch and the last success time for each projection. A projection can skip
unrelated events, so its checkpoint can trail the head even on an idle system.

**Rebuild** clears and replays one tenant’s order-throughput buckets up to the captured
checkpoint. Review the tenant and confirm only when you intend to change that read model.
Other tenant buckets and the shared checkpoint remain separate. Readers can observe
partial results while the rebuild runs. The business **Activity** page uses a retention
window, so old sample orders may have no current reading even after a successful rebuild.

## Reading the evidence correctly

- Business history checks `ViewOrder`, the server-resolved tenant and customer ownership.
  An order can be reconstructed before its read-model projection exists.
- Admin tools require `AccessAdminConsole` and support investigation across tenants.
- History comparisons cover the Sales order. Payments, shipments and returns have their
  own streams. The business timeline includes selected activity from these streams.
- Stream versions determine reconstruction order. Recorded timestamps can be backdated.
  The stream inspector interprets historical schemas using the current domain model.
  Use **Audit** for the stored schema and JSON. Formatting changes the display only.
- An actor ID may come from the initiating command. It does not prove that a person
  directly wrote each event. Empty actor metadata appears as **System or not recorded**.
- Audit pages show up to 50 rows, newest global position first. Paging retains a captured
  upper position. Refreshing or applying filters captures a new boundary. The row limit
  does not bound the database work needed to find matching tenants or actors.
- The history reader limits comparisons to 500 events. PostgreSQL checks for an
  extra row. Other providers capture the head before reading the requested prefix.
  The event inspector fetches up to eight headers per page and pins the upper version.
  Choose **Earlier** or **Later** to move through the capture and **Refresh to latest**
  to include new events. **JSON** loads just the selected event. **Change** reads
  the prefix needed for that comparison on orders with at most 500 events.
  Metadata and individual payloads remain available on longer streams.
- The Orders workspace supports history on all four event stores. Admin can compare
  orders on PostgreSQL, KurrentDB and DynamoDB. Audit and workflow tracing require
  PostgreSQL. For SQL Server, check worker health with `Workers --status`.
- Malformed metadata can prevent an audit page from loading. The UI reports the failure.
  Retained events support an audit trail without implying regulatory certification or
  cryptographic tamper evidence.

These interface changes require no additional database migration.
