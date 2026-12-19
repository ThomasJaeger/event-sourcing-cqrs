# Workspace gallery

Follow the same $29.97 order from the Orders workspace to the event that explains its cancellation.
These screenshots come from the running PostgreSQL demo. The desktop viewport is 1440 pixels wide and the phone viewport is 390 pixels wide.

[Orders workspace](#orders-workspace) · [Operations console](#operations-console) · [Phone views](#phone-views)

To try the example, follow the [setup instructions](../README.md#running-it) and the
[demo walkthrough](event-sourcing-demo-guide.md).

## Orders workspace

Select a row or its history button to open the timeline. Step 5 shows that the status changed from Placed to Cancelled and the total stayed at $29.97. Filters and ID search apply to the loaded page.

![Selected order, five recorded steps and the change at cancellation](ui-previews/2026-12-19/orders-desktop.png)

<details>
<summary>Guide and My orders</summary>

The guide walks through a cancellation. My orders shows the orders available to the signed-in account and the state of its live subscription.

![Workspace guide with the cancellation walkthrough](ui-previews/2026-12-19/business-home-desktop.png)

![Orders for the signed-in account with filters and live connection status](ui-previews/2026-12-19/my-orders-desktop.png)

</details>

<details>
<summary>Order details and comparison</summary>

The order page includes payment and delivery activity. Compare two steps to check the order's status, line items, shipping address and total without changing it.

![Cancelled order with items and activity](ui-previews/2026-12-19/order-detail-desktop.png)

![Order before and after cancellation with the changed status highlighted](ui-previews/2026-12-19/business-history-desktop.png)

</details>

<details>
<summary>Inventory and adjustments</summary>

Check the available, reserved and on-hand quantities. The forms show how to create a SKU and enter a stock adjustment with a reason.

![Stock levels by SKU](ui-previews/2026-12-19/inventory-desktop.png)

![Create inventory for a new SKU](ui-previews/2026-12-19/inventory-create-dialog.png)

![Stock adjustment with quantity and reason](ui-previews/2026-12-19/inventory-adjust-dialog.png)

</details>

<details>
<summary>Create and cancel an order</summary>

In this separate example, the operator reviews a $25.00 order before placing it. Cancelling an eligible order requires a reason and confirmation.

![Customer step of the four-step order form](ui-previews/2026-12-19/new-order-desktop.png)

![Shipping address, items and total ready for review](ui-previews/2026-12-19/new-order-review-desktop.png)

![Confirmation dialog with a cancellation reason](ui-previews/2026-12-19/order-cancellation-desktop.png)

</details>

<details>
<summary>Order activity</summary>

Read the last reported rate of order updates and the time of that reading.

![Latest throughput reading and update time](ui-previews/2026-12-19/order-activity-desktop.png)

</details>

## Operations console

With console access and an [Admin address configured](../README.md#running-it), **Inspect in Admin** opens the selected order version in a separate tab. The console checks its own sign-in. The **Change** view explains what the event did to the order.

![OrderCancelled at version 5, with the prior status and unchanged order total](ui-previews/2026-12-19/admin-stream-events-desktop.png)

<details>
<summary>Overview and event catalog</summary>

Enter a stream ID directly or use the catalog to find a stream. A bare order ID uses the default tenant.

![Console overview with investigation tools and separate read-model controls](ui-previews/2026-12-19/admin-home-desktop.png)

![Available stream IDs, event counts and dates](ui-previews/2026-12-19/admin-streams-desktop.png)

</details>

<details>
<summary>Event metadata and JSON</summary>

Use the metadata to identify the tenant, actor and correlation. The JSON view shows the event as interpreted by the current schema. The original documents are available in Audit.

![Recorded metadata for the selected version](ui-previews/2026-12-19/admin-metadata-desktop.png)

![Interpreted OrderCancelled payload](ui-previews/2026-12-19/admin-json-desktop.png)

</details>

<details>
<summary>Workflow trace</summary>

The five milestones explain why the order was cancelled and the payment authorization was voided. **All events** includes the five intermediate process-manager steps. Partial traces and correlations spanning multiple tenants always show all available events.

![Correlation catalog with event, stream and tenant counts](ui-previews/2026-12-19/admin-correlations-desktop.png)

![Reservation failure followed by order cancellation and payment void](ui-previews/2026-12-19/admin-correlation-trace-desktop.png)

![All ten events for the same correlation in recorded order](ui-previews/2026-12-19/admin-correlation-all-desktop.png)

</details>

<details>
<summary>Audit explorer</summary>

Filter by stream, actor, tenant or correlation. Expand **Stored JSON** to inspect the original payload and metadata.

![Audit trail of the cancelled order](ui-previews/2026-12-19/admin-audit-desktop.png)

![Stored cancellation reason and event metadata](ui-previews/2026-12-19/admin-audit-evidence-desktop.png)

</details>

<details>
<summary>Compare order history</summary>

Reconstruct the state after versions 4 and 5 using the aggregate's event handlers.

![Placed and cancelled order states side by side](ui-previews/2026-12-19/admin-order-history-desktop.png)

</details>

<details>
<summary>Projection status and rebuild</summary>

Compare each checkpoint with the event-store head. The position gap measures distance between two positions. A separate screen lets an operator review and confirm a rebuild of one tenant's order-throughput view.

![Projection checkpoints and position gaps](ui-previews/2026-12-19/admin-projections-desktop.png)

![Tenant-specific rebuild form before review and confirmation](ui-previews/2026-12-19/admin-rebuild-desktop.png)

</details>

## Phone views

On a narrow screen, history appears below the order list and event details appear below the version selector. Wide tables scroll within their own panels.

<details>
<summary>Orders and history preview</summary>

<img src="ui-previews/2026-12-19/orders-phone.png" width="390" alt="Order list with the selected order's recorded steps" />

</details>
<details>
<summary>Compare two steps</summary>

<img src="ui-previews/2026-12-19/business-history-phone.png" width="390" alt="Placed and cancelled versions on a phone" />

</details>
<details>
<summary>New order</summary>

<img src="ui-previews/2026-12-19/new-order-phone.png" width="390" alt="Customer step of the new order form" />

</details>
<details>
<summary>Inventory</summary>

<img src="ui-previews/2026-12-19/inventory-phone.png" width="390" alt="Available and reserved inventory on a phone" />

</details>
<details>
<summary>Stock adjustment</summary>

<img src="ui-previews/2026-12-19/inventory-adjust-dialog-phone.png" width="390" alt="Stock adjustment dialog on a phone" />

</details>
<details>
<summary>Guide</summary>

<img src="ui-previews/2026-12-19/business-home-phone.png" width="390" alt="Order workspace guide on a phone" />

</details>
<details>
<summary>Operations overview</summary>

<img src="ui-previews/2026-12-19/admin-home-phone.png" width="390" alt="Order and stream lookup in Admin" />

</details>
<details>
<summary>Event inspector</summary>

<img src="ui-previews/2026-12-19/admin-stream-events-phone.png" width="390" alt="Stream events and the selected cancellation" />

</details>
<details>
<summary>Workflow trace</summary>

<img src="ui-previews/2026-12-19/admin-correlation-trace-phone.png" width="390" alt="Cancellation milestones in order on a phone" />

</details>

[Back to the repository overview](../README.md#workspaces).
